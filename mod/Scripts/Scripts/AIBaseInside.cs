// AIBaseInside — 'inside the base' on the main base's range (S4): the very range the shared base judgement answers from
// (AIBaseArea's snapshot, ShareRangeNow), as a BaseShape; and the retreat point picked on it (the choice: Core/AIBaseRetreat.cs).
// Inside means the range's inside tiles only (not its edge or moat, which the shared judgement Covers counts too).
//   Shape / InShape / InShapeNow   the range as a shape; null / false without a real range (none, the disk of 20, the switch off)
//   RetreatPoint                   a member's retreat point: kept while picked in the same mode and still holding (per member),
//                                  the same frame and tile → the same answer
//   FarRetreatPoint                the home distance map's far origin: the same wherever the member stands
// Every caller is on the game thread; the snapshot is made again only when the shared range changes, its sorted inside tiles
// when first asked.
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static class AIBaseInside
{
    sealed class Snap
    {
        public object Key;                                  // AIBaseArea's snapshot when made (null: no shared range)
        public BaseShape Shape;                             // null: no real range
        public (int x, int y) BasePoint;
        List<(int x, int y)> _bySeed;
        public List<(int x, int y)> BySeed() => Shape == null ? null : _bySeed ?? (_bySeed = AIBaseRetreat.BySeed(Shape, BasePoint));
    }
    static Snap _snap;

    static Snap Now()
    {
        var sr = AIBaseArea.ShareRangeNow();
        var s = _snap;
        if (sr == null)
        {
            var mb = AIBase.WorldBase(); var bp = mb.set ? (mb.x, mb.y) : (0, 0);
            if (s != null && s.Key == null && s.BasePoint == bp) return s;
            return _snap = new Snap { BasePoint = bp };
        }
        var v = sr.Value;
        if (s != null && ReferenceEquals(s.Key, v.key)) return s;
        return _snap = new Snap { Key = v.key, BasePoint = (v.x, v.y), Shape = v.r.IsDisk ? null : v.r.ToBaseShape() };
    }

    /// <summary>The main base's range as a shape; null without a real range (no range, the disk of 20, basearea-share.off).</summary>
    public static BaseShape Shape() => Now().Shape;
    /// <summary>The tile is inside the main base's real range.</summary>
    public static bool InShape(int2 t) => Now().Shape?.Inside(t.x, t.y) ?? false;
    /// <summary>The tile the member stands on is inside the main base's real range.</summary>
    public static bool InShapeNow(World server, Entity player) => InShape(AIEdge.StandTile(server, AIBody.Pos(server, player)));

    internal sealed class State
    {
        public (int x, int y)? Last; public RetreatMode LastMode;      // the last retreat point and the mode it was picked in
        public int Frame = -1; public int2 FrameMe, FramePoint; public string FrameLabel = ""; public EnemyReach FrameHow;   // this frame's answer
    }
    private static State S => AIAgent.Cur.Get<State>(AISlot.BaseInside);
    /// <summary>This member's retreat state goes (the join ends, the world is left: AIBrain.Reset).</summary>
    public static void Reset() { AIAgent.Cur.Slots[AISlot.BaseInside] = null; }

    /// <summary>The member's retreat point (and how it reaches it, and the words for it).</summary>
    public static int2 RetreatPoint(World server, Entity player, out string label, out EnemyReach how)
    {
        var st = S;
        int2 me = AIEdge.StandTile(server, AIBody.Pos(server, player));
        int f = Time.frameCount;
        if (st.Frame == f && math.all(st.FrameMe == me)) { label = st.FrameLabel; how = st.FrameHow; return st.FramePoint; }
        var sn = Now();
        var tr = new AITileReader(server);
        var m = AIEdge.ReachNow(server, player);
        var doors = sn.Shape != null ? AIDoorFacts.InWindowLastByTile(server, me, AIEdge.ReachRange) : null;
        var input = new RetreatInput
        {
            Shape = sn.Shape, BasePoint = sn.BasePoint, M = m, Me = (me.x, me.y), BySeed = sn.BySeed,
            Stand = t => { var u = new int2(t.x, t.y); return tr.Walkable(u) && !AIPlaceGrid.SpawnPad(t.x, t.y) && (doors == null || !doors.ContainsKey(u)); },
            RingStand = t => tr.Walkable(new int2(t.x, t.y)),
            Last = st.Last, LastMode = st.LastMode,
        };
        var p = AIBaseRetreat.Pick(input, out how, out label, out var mode);
        st.Last = p; st.LastMode = mode;
        var pt = new int2(p.x, p.y);
        st.Frame = f; st.FrameMe = me; st.FramePoint = pt; st.FrameLabel = label; st.FrameHow = how;
        return pt;
    }

    /// <summary>The far origin of the home distance map: the same point wherever the member stands.</summary>
    public static int2 FarRetreatPoint(World server)
    {
        var sn = Now();
        var tr = new AITileReader(server);
        var p = AIBaseRetreat.Far(sn.Shape, sn.BasePoint, sn.BySeed,
            t => tr.Walkable(new int2(t.x, t.y)) && !AIPlaceGrid.SpawnPad(t.x, t.y), t => tr.Walkable(new int2(t.x, t.y)));
        return new int2(p.x, p.y);
    }
}
