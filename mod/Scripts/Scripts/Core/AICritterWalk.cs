// AICritterWalk — small ambient critters on a walk's tiles (critterpass, 2026-11-26; 사용자 "그런 사소한 이유로 가던 길이 그냥 중단되면
// 결함": a walk must not end or detour because of a critter). Unity-free (core-tests CP).
//
// Live run (2026-11-25 걷기불일치-고침 critter-investigate.md): the dig's walk child ended "no way" 10 times on a route tile held by a
// CritterWorm / YellowFirefly, WalkMismatch ended a dig twice on a firefly, the navigator replanned 64 times around critters. Walking was the
// one system that still counted a critter's tile as blocked (since the first commit: "every non-trigger collider blocks"); the charge
// prediction, the combat walk map, placing and RetargetBeside already read it open.
//
// A (AIObjects.Compute): a critter's tile is not a blocked tile when its body does not collide with the player's — decided per critter kind
// from the real runtime colliders: every leaf of the player's collider against every leaf of the critter's (Decide). Two leaves stop each
// other only when both answer contacts (Collide / CollideRaiseCollisionEvents — a trigger or None leaf never stops a body) and their filters
// enable the pair (Unity.Physics CollisionFilter.IsCollisionEnabled; the game side passes the real one, FilterEnabled is the same rule for the
// offline checks). The player's filter not read: CritterCollider-layer critters (the crawling ones: CritterWorm belongsTo=0x8000) open, the
// others blocked as before (YellowFirefly is on 0x18 = EnemyTrigger|EnemyCollider). The tile stays named (AIObjects.CritterOnly / ObjectAt).
//
// C (AITunnel TunnelSkill): a critter tile still counted blocked (a kind that does collide) that ends the dig's walk ("no way", the first
// blocked route tile held only by a critter) or the next step's walk check (WalkMismatch on such a tile) does not end the dig: the plan and the
// next leg measured ahead are dropped, the dig waits WaitSeconds (the critter moves on) and plans again — at most MaxRetries times a dig
// (Retry), then it ends as before.
using System;
using System.Collections.Generic;
using System.Text;
using Unity.Mathematics;

public static class AICritterWalk
{
    public const uint CritterLayer = 0x8000;   // the game's PhysicsLayerID.CritterCollider

    /// <summary>One leaf of a collider: its filter and whether it answers contacts (CollisionResponsePolicy Collide or
    /// CollideRaiseCollisionEvents; a trigger or None leaf stops no body).</summary>
    public struct Leaf { public uint BelongsTo, CollidesWith; public int Group; public bool Solid; }

    /// <summary>Unity.Physics CollisionFilter.IsCollisionEnabled, the same rule: a shared positive group always collides, a shared negative
    /// group never; else each belongs to a layer the other collides with.</summary>
    public static bool FilterEnabled(Leaf a, Leaf b)
    {
        if (a.Group > 0 && a.Group == b.Group) return true;
        if (a.Group < 0 && a.Group == b.Group) return false;
        return (a.BelongsTo & b.CollidesWith) != 0 && (b.BelongsTo & a.CollidesWith) != 0;
    }

    /// <summary>Whether a body of these leaves stops the other's: a pair of solid leaves whose filters enable it.</summary>
    public static bool Blocks(IList<Leaf> player, IList<Leaf> critter, Func<Leaf, Leaf, bool> enabled = null)
    {
        enabled = enabled ?? FilterEnabled;
        foreach (var p in player) if (p.Solid) foreach (var c in critter) if (c.Solid && enabled(p, c)) return true;
        return false;
    }

    public struct Verdict
    {
        public bool Open;       // the critter's tile is open for walking
        public bool Fallback;   // decided without one of the filters (not kept for good: read again later)
        public string Line;     // the one log line of this kind
    }

    /// <summary>Design A: whether a critter of this kind holds its tile shut for walking. player / critter: the leaves read (null: not read).
    /// The critter not read: blocked (as before, fallback). No solid critter leaf: open. The player's filter not read (or no solid leaf):
    /// fallback — open only when every solid leaf of the critter belongs to the CritterCollider layer alone. Else open when no pair of solid
    /// leaves collides (enabled: the real IsCollisionEnabled in the game; FilterEnabled by default).</summary>
    public static Verdict Decide(string kind, IList<Leaf> player, IList<Leaf> critter, Func<Leaf, Leaf, bool> enabled = null)
    {
        var v = new Verdict();
        string head = $"OBJECTS: critter kind={kind}";
        const string tail = " (critterpass, once per kind)";
        if (critter == null || critter.Count == 0)
        {
            v.Open = false; v.Fallback = true;
            v.Line = $"{head} walk=blocked — fallback: the critter's collider not read (blocked as before){tail}";
            return v;
        }
        bool anySolid = false; foreach (var c in critter) if (c.Solid) anySolid = true;
        bool playerRead = false; if (player != null) foreach (var p in player) if (p.Solid) playerRead = true;
        string cw = LeavesText(critter);
        if (!anySolid)
        {
            v.Open = true;
            v.Line = $"{head} walk=open — critter {cw}: no leaf answers contacts{(playerRead ? $"; player {LeavesText(player)}" : "")}{tail}";
            return v;
        }
        if (!playerRead)
        {
            v.Fallback = true;
            bool critterLayerOnly = true;
            foreach (var c in critter) if (c.Solid && (c.BelongsTo == 0 || (c.BelongsTo & ~CritterLayer) != 0)) critterLayerOnly = false;
            v.Open = critterLayerOnly;
            v.Line = $"{head} walk={(v.Open ? "open" : "blocked")} — fallback: the player's collider filter not read{(player == null ? "" : " (no leaf answers contacts)")}; critter {cw}; "
                + $"CritterCollider-layer (0x{CritterLayer:X}) critters open, others blocked as before{tail}";
            return v;
        }
        bool blocks = Blocks(player, critter, enabled);
        v.Open = !blocks;
        v.Line = $"{head} walk={(v.Open ? "open" : "blocked")} — player {LeavesText(player)}; critter {cw}; {(blocks ? "a leaf pair collides" : "no leaf pair collides")}{tail}";
        return v;
    }

    /// <summary>The solid leaves as belongsTo/collidesWith (the group when not 0), and how many leaves answer no contact.</summary>
    public static string LeavesText(IList<Leaf> leaves)
    {
        if (leaves == null) return "not read";
        var sb = new StringBuilder(); int off = 0;
        foreach (var l in leaves)
        {
            if (!l.Solid) { off++; continue; }
            if (sb.Length > 0) sb.Append(", ");
            sb.Append($"belongsTo=0x{l.BelongsTo:X} collidesWith=0x{l.CollidesWith:X}");
            if (l.Group != 0) sb.Append($" group={l.Group}");
        }
        if (sb.Length == 0) sb.Append("no solid leaf");
        if (off > 0) sb.Append($" (+{off} trigger/none leaves)");
        return sb.ToString();
    }

    /// <summary>One object's footprint into the blocked tiles (AIObjects.Compute). An open critter's tiles are not blocked; a critter's tile is
    /// still named (critters, what) unless a solid object holds it; a solid object's tile is blocked and named, and no longer critter-only.</summary>
    public static void Footprint<T>(int2 baseT, int2 size, bool critter, bool critterOpen, T id, HashSet<int2> res, HashSet<int2> critters, HashSet<int2> solid, Dictionary<int2, T> what)
    {
        for (int x = 0; x < size.x; x++)
            for (int y = 0; y < size.y; y++)
            {
                var tt = baseT + new int2(x, y);
                if (!(critter && critterOpen)) res.Add(tt);
                if (critter) { if (!solid.Contains(tt)) { critters.Add(tt); if (!what.ContainsKey(tt)) what[tt] = id; } }
                else { solid.Add(tt); critters.Remove(tt); what[tt] = id; }
            }
    }

    // ------------------------------------------------------------------------------------------------ C: wait for the critter, plan again
    public const int MaxRetries = 3;
    public const float WaitSeconds = 0.75f;

    public enum Outcome { NotCritter, Retry, Spent }

    /// <summary>A dig's critter retries (one per TunnelSkill). Take, when a walk was stopped at a tile: NotCritter (the tile is not held only
    /// by a critter: the dig ends as before, nothing counted), Retry (counted; the dig waits WaitSeconds from now and plans again) while
    /// retries are left, else Spent (the dig ends as before).</summary>
    public sealed class Retry
    {
        // fardest 3 (Core/AIFarDest): the same retry for an object on the walk, with no wait (an object does not move on)
        private readonly float _wait;
        public Retry() : this(WaitSeconds) { }
        public Retry(float waitSeconds) { _wait = waitSeconds; }
        public int Count { get; private set; }
        public float WaitUntil { get; private set; } = float.NegativeInfinity;
        public Outcome Take(bool critterOnly, float now)
        {
            if (!critterOnly) return Outcome.NotCritter;
            if (Count >= MaxRetries) return Outcome.Spent;
            Count++; WaitUntil = now + _wait;
            return Outcome.Retry;
        }
        public bool Waiting(float now) => now < WaitUntil;
        public bool Spent => Count >= MaxRetries;
    }

    /// <summary>The retry's log line (where: "the walk found no way" / "plan/walk mismatch").</summary>
    public static string RetryLine(int step, string where, int x, int y, string what, int n) =>
        $"SKILL 파들어가기: step {step}: critter retry {n}/{MaxRetries} — {where} at ({x},{y}), held only by a critter ({what}); the plan and the next leg dropped, planned again in {WaitSeconds:F2}s";

    /// <summary>The line when the retries are spent (the dig then ends as before).</summary>
    public static string SpentLine(int step, string where, int x, int y, string what) =>
        $"SKILL 파들어가기: step {step}: critter retries spent ({MaxRetries}/{MaxRetries}) — {where} at ({x},{y}), held only by a critter ({what}); the dig ends as before";
}
