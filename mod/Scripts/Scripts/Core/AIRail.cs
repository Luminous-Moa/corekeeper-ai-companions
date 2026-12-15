// 레일 보호 (조각 R, 사용자 결정 3, 2026-11-15; work/2026-11/2026-11-14-기지범위LLM/design-s4.md 14장): a rail tile
// (TileType.rail) is the user's wherever it is — the AI does not take it away. Distance does not matter, the base range
// is not asked and there is no switch. The walls of a rail tunnel are not protected. Natural rails are protected too.
// What takes a rail away (user, 2026-11-15, and the game code; impl-r.md): a swing with bare hands or with anything that
// is not a weapon / pickaxe (a block, a seed, food …) whose hit lands on the rail cell, and an explosion whose reach holds
// it. A sword or a pickaxe does not; a wall / object cannot be placed on it (the game refuses).
// Unity-free: the tile type is an int (the game enum's value). The game side reads a cell's layers (AIRailRead.At) and
// asks AnyRail; the farm side (dev-d3, its C4) calls the same functions.
using System;
using System.Collections.Generic;

public static class AIRail
{
    public const int TileRail = 73;            // (int)TileType.rail in the game this was made against (= AIBaseAreaScan.TileRail)
    public const string RefuseTag = "rail";    // the refusal value: a skill's Reason / Finish text carries "rail: …" (14.4)
    public const string RefusePrefix = RefuseTag + ": ";

    // the value used: TileRail, or the game's own enum value when it differs (UseGameValue at the first read, 14.2:
    // "다르면 로그 + 게임 enum 값을 씀" — never "no tile is a rail")
    private static int _rail = TileRail;
    public static int Rail => _rail;

    // the game's (int)TileType.rail against TileRail: null when they agree, else the line to log (and the game's value is
    // used from now on)
    public static string UseGameValue(int gameRail)
    {
        _rail = gameRail;
        return gameRail == TileRail ? null : $"rail: tile type value differs from the Core table: game rail={gameRail}, Core TileRail={TileRail}; the game's value is used";
    }

    public static bool IsRailType(int tileType) => tileType == _rail;

    // any layer of the cell (not only the top one: a rail under another walkable layer counts too) is a rail
    public static bool AnyRail(IReadOnlyList<int> layerTileTypes)
    {
        if (layerTileTypes == null) return false;
        for (int i = 0; i < layerTileTypes.Count; i++) if (IsRailType(layerTileTypes[i])) return true;
        return false;
    }

    // a refusal sentence with the tag, and whether a skill's reason / finish text carries one (anywhere: a parent skill
    // puts the child's reason inside its own sentence, e.g. "파들어가기 실행 실패: rail: …")
    public static string Refuse(string text) => RefusePrefix + text;
    public static bool IsRefusal(string text) => text != null && text.IndexOf(RefusePrefix, StringComparison.Ordinal) >= 0;

    // ---- swings (14.3 6번, 사용자 사실 2026-11-15 "주먹으로 때리면 캐져 무기 제외하고 아무거나 들고 때리거나 맨손으로 때리면 돼")

    // A swing with this hand never takes a tile away: an unbroken melee weapon (the game: a MeleeWeapon swing only hits
    // certain objects — PlayerController.TryDealDamageToAnyEntity canOnlyHitCertainObjects, so DealDamageToObject never
    // takes its tile branch flag6) or an unbroken pickaxe (user: "칼이랑 곡괭이로 레일 못 부숴"). Everything else — bare
    // hands, a broken weapon / pick (the game reads a broken item's type as no weapon: GetEquippedObjectType heldItemIsBroken),
    // a block, seed, food, other tools, ranged / magic weapons (not confirmed) — may hit the cell it aims at.
    // objectType "" = bare hands.
    public static bool SwingSafe(string objectType, bool broken) => !broken && (objectType == "MeleeWeapon" || objectType == "MiningPick");

    // A primary press of an instrument plays it (AIInventory): no swing. Everything else that is not SwingSafe is judged —
    // also a hoe / water can / seeder held for a left-button swing (a fight, AICombatDecide OtherArms): the farm's own
    // presses go out as the right button with an aimed point (AIFarm, bi.hasPoint) and never come here (검수 M1).
    public static bool SwingJudgedElsewhere(string objectType) => objectType == "Instrument";

    // The points a swing's hit can land on (PlayerController.CalculateTargetHitPosition :5667-5687): position + 0.6 × the
    // facing; when aiming (wasAiming) and the aim is less than 110° off that facing, position + the aim clamped to 0.95
    // tiles instead (검수 M2: only that point, as the game). Two facings are given — the one sent now and the one the
    // server shows (it may still be turning) — and each gives its point. Distinct points, in that order.
    public static List<(float x, float y)> SwingPoints(float px, float py, float aimX, float aimY, bool aim, float faceX, float faceY, float serverFaceX, float serverFaceY)
    {
        var res = new List<(float x, float y)>();
        float al = (float)Math.Sqrt(aimX * aimX + aimY * aimY);
        void For(float fx, float fy)
        {
            (float x, float y) p;
            float fl = (float)Math.Sqrt(fx * fx + fy * fy);
            // Vector3.Angle(aim, facing) < 110°: cos(angle) > cos(110°)
            if (aim && al > 1e-4f && fl > 1e-4f && (aimX * fx + aimY * fy) / (al * fl) > Cos110)
            { float k = Math.Min(al, 0.95f) / al; p = (px + aimX * k, py + aimY * k); }
            else p = (px + fx * 0.6f, py + fy * 0.6f);
            if (!res.Contains(p)) res.Add(p);
        }
        For(faceX, faceY);
        For(serverFaceX, serverFaceY);
        return res;
    }
    private const float Cos110 = -0.34202014f;

    // the game rounds a hit point to its cell (RoundToInt3; half to even like Math.Round)
    public static (int x, int y) CellOf(float x, float y) => ((int)Math.Round((double)x), (int)Math.Round((double)y));

    public static List<(int x, int y)> SwingCells(float px, float py, float aimX, float aimY, bool aim, float faceX, float faceY, float serverFaceX, float serverFaceY)
    {
        var res = new List<(int x, int y)>();
        foreach (var p in SwingPoints(px, py, aimX, aimY, aim, faceX, faceY, serverFaceX, serverFaceY)) { var c = CellOf(p.x, p.y); if (!res.Contains(c)) res.Add(c); }
        return res;
    }

    // A sledge hits every damageable cell in a square round its hit cell (PlayerController.TryDealSledgeDamage :5055-5100:
    // ±round(hitSize/2), at most ±4; the size is the item's data, not read here), whatever else the swing hit — the area
    // loop does not ask whether an enemy was hit. So for a sledge the cells within 2 of the hit cell are looked at (a 3-wide
    // hit box rounds to 2), and an enemy in reach does not let it through. Whether it takes a rail: 실기 필요. 0 = the hit cell only.
    public static int SwingSpread(string objectType) => objectType == "Sledge" ? 2 : 0;

    public static List<(int x, int y)> Spread(List<(int x, int y)> cells, int r)
    {
        if (r <= 0) return cells;
        var res = new List<(int x, int y)>();
        foreach (var c in cells)
            for (int dx = -r; dx <= r; dx++)
                for (int dy = -r; dy <= r; dy++) { var t = (c.x + dx, c.y + dy); if (!res.Contains(t)) res.Add(t); }
        return res;
    }

    // 검수 H2: an enemy the swing hits keeps it off the cell (PlayerController :5291-5292 — a hit enemy with
    // enemyBlocksHittingObjects makes canOnlyHitCertainObjects, so :5994 flag6 is false). enemyBlocksHittingObjects is true
    // but for cattle, and for a pick / sledge / drill / beam weapon against an enemy marked
    // DontBlockPlayerFromHittingObjectsWhenMiningPickEquipped (:5535-5545). So the protection counts for every hand but
    // those four (a broken item is read as NonUsable: it counts), and never for cattle.
    public static bool EnemyBlocksTileHit(string objectType, bool broken)
        => broken || !(objectType == "MiningPick" || objectType == "Sledge" || objectType == "DrillTool" || objectType == "BeamWeapon");

    // An enemy taken as hit by the swing (재검수 3): its centre within EnemyReach of the hit point AND in front of the AI
    // (less than 90° off the line from the AI to the hit point — a 0.6-round circle round the point still reaches beside
    // the AI). The hand's hit collider is not read; an enemy body is about 0.3–0.5 tiles round, so 0.6 keeps to enemies
    // the swing surely reaches. The value is to be set by the live run (impl-r.md §6). The game side also leaves out cattle,
    // the dead, the destroyed and an enemy immune to damage (ImmuneToDamageCD Immune: PlayerController :5491-5496 moves it
    // to the end of the hits; a burrowed / invulnerable enemy is no shield).
    public const float EnemyReach = 0.6f;
    public static bool EnemyShields(float px, float py, float hx, float hy, float ex, float ey)
    {
        float dx = ex - hx, dy = ey - hy;
        if (dx * dx + dy * dy > EnemyReach * EnemyReach) return false;
        return (ex - px) * (hx - px) + (ey - py) * (hy - py) > 0f;
    }

    // The rail cell a swing would take, or null: each hit point's cell (a sledge: the square round it) that holds a rail,
    // unless an enemy is hit at that point and the hand lets the enemy keep the swing off the cell. The rail is looked at
    // first: enemyNear is asked only for a point whose cell holds a rail (재검수 2 — no enemy read where there is no rail),
    // and never for a sledge's square (its area hits whatever the enemy).
    public static (int x, int y)? RailHit(List<(float x, float y)> points, int spread, Func<(int x, int y), bool> isRail, Func<float, float, bool> enemyNear, bool enemyBlocks)
    {
        foreach (var p in points)
        {
            var cells = Spread(new List<(int x, int y)> { CellOf(p.x, p.y) }, spread);
            foreach (var c in cells)
            {
                if (!isRail(c)) continue;
                if (spread == 0 && enemyBlocks && enemyNear != null && enemyNear(p.x, p.y)) break;   // kept off this point's cell
                return c;
            }
        }
        return null;
    }

    // 재검수 1: a fight skill (InFight on the game side) is never ended by the hold — its misses are held back and it goes on
    // (the combat script counts a failed end as a script error and lets the fight go at the second; an attack choice is
    // left out after two). Other skills end after RailHoldSeconds.
    public static bool EndsOnHold(bool fight) => !fight;

    // 검수 M4: a swing held back again and again leaves the skill standing there pressing. After RailHoldSeconds of holds in
    // the same skill run (no swing of it let through in between, no gap longer than RailHoldGap) the body ends the skill
    // with the rail reason. 3 s: a swing every ~0.5 s (MineSkill presses every tick at reach, BreakSkill / PickupSkill
    // 0.3 s of each 0.5 s) gives ~6 held swings — more than a turn or a step settling (a hold that clears by itself goes
    // within a swing or two) — and it ends before the skills' own no-progress notes (MineSkill 6 s, BreakSkill 5 s,
    // RootSkill 12 s), so the reason said is the rail and not "the hand is too weak".
    public const float RailHoldSeconds = 3f;
    public const float RailHoldGap = 1f;
    public sealed class Hold
    {
        public int Run = -1; public float First = -1f, Last = -1f; public string Reason = ""; public string Shape = ""; public string Target = null;
        public void Held(int run, float now, string reason, string shape = null, string target = null)
        {
            if (run != Run || Last < 0f || now - Last > RailHoldGap) { Run = run; First = now; }
            Last = now; Reason = reason; Shape = shape ?? reason; Target = target;
        }
        public void Sent(int run) { if (run == Run) { Run = -1; First = Last = -1f; Reason = ""; Shape = ""; Target = null; } }
        // the reason when this run has been held long enough to end it, else null
        public string TooLong(int run, float now) => run == Run && First >= 0f && now - Last <= RailHoldGap && Last - First >= RailHoldSeconds ? Reason : null;
        public bool TryTooLong(int run, float now, out string reason, out string shape, out string target)
        {
            if (run == Run && First >= 0f && now - Last <= RailHoldGap && Last - First >= RailHoldSeconds)
            { reason = Reason; shape = string.IsNullOrEmpty(Shape) ? Reason : Shape; target = Target; return true; }
            reason = shape = target = null; return false;
        }
        // the reason when this run was held a moment ago (a skill's own failure sentence says the rail, not the hand)
        public string Recent(int run, float now) => run == Run && Last >= 0f && now - Last <= RailHoldGap ? Reason : null;
        public bool TryRecent(int run, float now, out string reason, out string shape, out string target)
        {
            if (run == Run && Last >= 0f && now - Last <= RailHoldGap)
            { reason = Reason; shape = string.IsNullOrEmpty(Shape) ? Reason : Shape; target = Target; return true; }
            reason = shape = target = null; return false;
        }
    }

    // 14.5 R-치기 전투 (HEAD 결정 2026-11-15: 막음, 검수 H2 반영): a swing that would land on a rail cell is held back in a
    // fight too (the combat script, an attack, a close fight). A swing that hits an enemy in reach is let through (RailHit:
    // the game keeps such a swing off the cell), so what is held is a miss that would fall on the cell — the fight loses
    // little. false = in a fight only logged ("COMBAT swing at rail tile").
    public const bool CombatSwingBlocks = true;

    public enum SwingVerdict { Swing, LogOnly, Hold }

    // What the body does with a primary press: a safe hand or no rail cell hit (RailHit) → swing; a rail cell in a fight →
    // hold (log only with CombatSwingBlocks false); a rail cell otherwise → hold (the press is not sent; after
    // RailHoldSeconds the skill is ended with the rail reason).
    public static SwingVerdict Judge(bool safeHand, bool railCell, bool fight)
        => safeHand || !railCell ? SwingVerdict.Swing : fight && !CombatSwingBlocks ? SwingVerdict.LogOnly : SwingVerdict.Hold;
}
