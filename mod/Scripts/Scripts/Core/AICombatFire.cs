// AICombatFire — 원거리 R1 (2026-11-23; 전투 전종 설계 개정 2, 4절 · 6절 단계 8 = design-2c.md 2c-1; R0 측정 result.md). Unity-free
// (core-tests CSR). Our character's straight-shot ranged weapon: which items count, the line a shot flies along, the shot gate's
// numbers, the musket's recoil, the shots' fates and the stop rules. The body's ranged form is in Core/AICombatBody.cs (Ranged).
//
//   RangedOk / PickRanged   the candidates (4.2): a RangeWeapon item, unbroken, a straight projectile — not a mana weapon (R3), not a
//                           mortar / indirect projectile, not a warm-up gun (the minigun), no explosion; with more than RangedWearShots
//                           of durability left (4.5). The pick: the largest damage per second (the record's damage / cooldown); ties
//                           the hotbar, no recoil, the lower slot.
//   Cells / FireLine        design-2c 4.1: the cells a shot crosses (cell = floor(p + 0.5), every cell the segment touches, both at
//                           an exact corner — more than the game's DDA, which takes one); my cell and the target's are left out. Three
//                           lines: the centre and ±FireSidePad; Open = the centre is clear, Wide = all three. What shuts (4.2 + 2c-0
//                           measured): an earth wall (the arrow-wall tiles), a shut door, an object cell of the walk map (a chest, a
//                           workbench, a pot: they stop the arrow and break in 1~2), a cell not read, a learned block (8.2); a
//                           creature that is not an enemy (cattle) within FireBodyPad of the line (it is hit). What passes: ore,
//                           fences, water, roots (measured), a player (PvP off), another enemy (it is hit: EnemyBetween).
//   ShotGate / NextThreat   the strike gate of a shot (design-2c 5.2-2): a shot slows the walk for ShotLen at KBow — the same sum as
//                           the melee gate with those two; the next wind-up is the later of its cooldown and its walk to its start
//                           range ((d − reach) / chase), and while it is walking in, the way out is reckoned from that start range
//   RecoilClear             R0 5절: a recoil weapon (the musket) is fired only with RecoilTiles + RecoilPad open behind me (away from the aim)
//   ShotFate / FireMemory   design-2c 8.1 · 8.2: one shot's fate; MissStopShots shots in a row from one place that missed: a stopped
//                           one makes a learned block at its cell (LearnedBlockSeconds), lost ones only shrink ShootMax for the fight
//   JumpShotOk              a jump kind (3.3 J '원거리만(R1 뒤): 원거리 + 착지 회피'): no new shot when its air starts within StopBeforeAir
//   TakeMode                4.3 rows 1 · 10 at the take: which weapon the fight is taken with (Melee / Ranged / None = P2's flight)
using System;
using System.Collections.Generic;

public enum FireCell : byte { Clear, Wall, Door, Object, Unread, Learned }
public enum FireBodyKind : byte { Creature, Player, Enemy }

public struct FireBody { public float X, Y; public FireBodyKind Kind; public string Name; }

public struct FireLineOut
{
    public bool Open, Wide;          // the centre line is clear / all three are
    public int BlockX, BlockY;       // the first cell (or body place) that shut the centre line
    public string Why;               // "" open; wall | door | object | unread | learned | creature:<name> | body:<name>
    public bool EnemyBetween;        // another enemy near the line (it would be hit first)
    public bool SideShut;            // only a side line is shut (Open, not Wide)
    public string Text() => $"open={(Open ? 1 : 0)} wide={(Wide ? 1 : 0)}{(Open ? "" : $" block=({BlockX},{BlockY}):{Why}")}{(EnemyBetween ? " enemyBetween=1" : "")}";
}

// one carried ranged item as the pick sees it (S/AICombatArms.ReadRanged fills it from the item and its prefab)
public struct CombatRangedArm
{
    public int Slot; public string Id, Type;
    public bool Broken, Read;        // Read: the prefab's components were read
    public bool Mana;                // ConsumesManaCD (a staff, a sceptre: R3)
    public bool Curved;              // the projectile is a mortar / an indirect one (or the weapon aims a mortar)
    // 검수 r1-1 I1: the projectile does not fly straight — the components / fields on its prefab that bend or return it, "" none:
    // homing (HomingProjectileCD), pingPong (PingPongProjectileCD.pingPongDuration > 0: comes back — RazorFlake), zigZag (ZigZagProjectileCD
    // or PingPongProjectileCD.zigZag), bounce (BouncingProjectileCD / PingPongProjectileCD.maxBounceCount > 0: off walls — GalaxiteChakram),
    // groundBounce (GroundBouncableProjectileCD), continuous (ContinouslyDamagingProjectileCD: it lingers), speedCurve (PingPongProjectileCD
    // .useSpeedCurve: slows / stops on its way — BubbleGun, VoidOrbGun)
    public string Bend;
    public bool WindupBounce;        // RangeWeaponCD.bounceAtMaxWindup (the throwing daggers, the crossbows): only a shot held to its full wind-up bounces — kept (its first leg is the same line)
    public bool Warmup;              // WarmupCD (the minigun)
    public int Explosion;            // RangeWeaponCD.explosionSize
    public float Recoil;             // RangeWeaponCD.recoilForce (the musket)
    public float Cooldown;           // the record's cooldown (CooldownCD)
    public int Damage;               // the record's damage at its level (≤ 0 not read)
    public int Durability, MaxDurability;   // the item's amount (= durability) and the prefab's DurabilityCD.maxDurability (≤ 0: none — no wear)
    public float ProjSpeed;          // tiles/s (≤ 0 not read)
    public int Extra;                // extra projectiles (a spread of arrows)
}

public enum CombatShotFate { Hit, OtherEnemy, OtherPlayer, OtherCreature, OtherObject, Stopped, Lost, Unread }

// a fight's memory of its shots (the stop rules, the learned blocks, the shrunk reach)
public sealed class FireMemory
{
    public int MissRun; public float MissX, MissY; public bool MissStopped; public int StopX, StopY; public bool HasStop;
    public readonly List<(int x, int y, float until)> Learned = new List<(int, int, float)>();
    public float ShootMax = -1f;     // < 0: CombatScriptParams.ShootMaxTiles
    public int Shrinks, Blocks;
    public void Reset() { MissRun = 0; MissStopped = false; HasStop = false; Learned.Clear(); ShootMax = -1f; Shrinks = 0; Blocks = 0; }
    public bool IsLearned(int x, int y, float now)
    {
        for (int k = Learned.Count - 1; k >= 0; k--)
        {
            if (Learned[k].until < now) { Learned.RemoveAt(k); continue; }
            if (Learned[k].x == x && Learned[k].y == y) return true;
        }
        return false;
    }
    public float Max(CombatScriptParams P) => ShootMax > 0f ? ShootMax : P.ShootMaxTiles;
}

public enum CombatWeaponMode { None, Melee, Ranged }

public static class AICombatFire
{
    public static int CellOf(float v) => (int)Math.Floor(v + 0.5f);

    // ---- 4.2: the candidates
    public static bool RangedOk(in CombatRangedArm a, out string why)
    {
        why = "";
        if (a.Type != "RangeWeapon") { why = "type:" + (a.Type ?? "?"); return false; }   // throwing / beam / summoning: not R1's (4.2 뺌)
        if (a.Broken) { why = "broken"; return false; }
        if (!a.Read) { why = "unread"; return false; }
        if (a.Mana) { why = "mana"; return false; }          // R3
        if (a.Curved) { why = "mortar"; return false; }
        if (!string.IsNullOrEmpty(a.Bend)) { why = "bend:" + a.Bend; return false; }   // 검수 r1-1 I1: only a straight shot (R1 '곧게 나는 탄')
        if (a.Warmup) { why = "warmup"; return false; }
        if (a.Explosion > 0) { why = "explosion"; return false; }
        return true;
    }
    // R1 실기 결함 3 (cs-bow-chakram: a chakram only, 'cannot flee' in a dead end, downed by hits with nothing in the hand): the last resort
    // when there is no way to run and no weapon the body fights with — any unbroken RangeWeapon not worn, even one that is no candidate
    // (bend / mana / mortar / warm-up / explosion: it still deals damage where it lands); its fates do not teach the stop rules
    public static bool LastResortOk(in CombatRangedArm a, CombatScriptParams P) => a.Type == "RangeWeapon" && !a.Broken && a.Read && !Worn(a, P);
    public static int PickLastResort(IReadOnlyList<CombatRangedArm> arms, CombatScriptParams P, int notSlot = -1)
    {
        int best = -1; float bestDps = -1f;
        if (arms != null)
            for (int k = 0; k < arms.Count; k++)
            {
                var a = arms[k];
                if (a.Slot == notSlot || !LastResortOk(a, P)) continue;
                float dps = a.Damage > 0 ? a.Damage / Math.Max(0.1f, a.Cooldown > 0f ? a.Cooldown : 0.7f) : 0f;
                if (best < 0 || dps > bestDps + 1e-3f || Math.Abs(dps - bestDps) <= 1e-3f && (a.Slot < 10) && arms[best].Slot >= 10) { best = k; bestDps = dps; }
            }
        return best;
    }

    // whether it stays after a shot: one with no durability goes with it, but for a legendary one (the game's RangeWeaponSlot)
    public static bool Stays(int maxDurability, bool legendary) => maxDurability > 0 || legendary;

    // 4.5: worn down to RangedWearShots shots or fewer (no wear when the item has no durability)
    public static bool Worn(in CombatRangedArm a, CombatScriptParams P) => a.MaxDurability > 0 && a.Durability <= P.RangedWearShots;
    public static bool Worn(int durability, int maxDurability, CombatScriptParams P) => maxDurability > 0 && durability <= P.RangedWearShots;

    // the ranged pick: of the candidates not worn (and not notSlot), the largest damage per second; -1 none
    public static int PickRanged(IReadOnlyList<CombatRangedArm> arms, CombatScriptParams P, out string why, int notSlot = -1)
    {
        CombatMyEffects none = default;
        return PickRanged(arms, in none, P, out why, notSlot);
    }

    // Picks the highest effective-DPS ranged candidate applying reinforcement and player ranged modifiers.
    public static int PickRanged(IReadOnlyList<CombatRangedArm> arms, in CombatMyEffects me, CombatScriptParams P, out string why, int notSlot = -1)
    {
        why = "후보 없음";
        if (arms == null) return -1;
        int best = -1; float bestDps = 0f;
        for (int k = 0; k < arms.Count; k++)
        {
            var a = arms[k];
            if (a.Slot == notSlot || !RangedOk(a, out _) || Worn(a, P)) continue;
            int baseDmg = a.Damage > 0 ? AIGearWear.WeaponDamage(a.Damage, a.Durability, a.MaxDurability) : 0;
            float dps = baseDmg > 0
                ? AICombatFacts.EffectiveDps(baseDmg, a.Cooldown, ranged: true, isMiningTool: false, isBoss: false, in me, hasReduction: false, 0, 0, 0)
                : 0f;
            bool better = best < 0;
            if (!better)
            {
                var b = arms[best];
                if (Math.Abs(dps - bestDps) > 1e-3f) better = dps > bestDps;
                else if ((a.Slot < 10) != (b.Slot < 10)) better = a.Slot < 10;
                else if ((a.Recoil > 0f) != (b.Recoil > 0f)) better = a.Recoil <= 0f;
                else better = a.Slot < b.Slot;
            }
            if (better) { best = k; bestDps = dps; }
        }
        if (best >= 0) { var b = arms[best]; why = $"초당 피해 {bestDps:0.#}(한 발 {b.Damage}, {b.Cooldown:0.##}초){(b.Recoil > 0f ? ", 반동" : "")}{(b.MaxDurability > 0 ? $", 내구 {b.Durability}" : "")}"; }
        return best;
    }
    public static string RangedText(IReadOnlyList<CombatRangedArm> arms, CombatScriptParams P)
    {
        if (arms == null || arms.Count == 0) return "-";
        var l = new List<string>();
        foreach (var a in arms) l.Add($"slot{a.Slot}:{a.Id}" + (RangedOk(a, out string w) ? (Worn(a, P) ? $" worn{a.Durability}" : $" ok{(a.Recoil > 0f ? ",recoil" : "")}") : " " + w));
        return string.Join(" | ", l);
    }

    public interface IFireCellReader
    {
        FireCell Read(int x, int y);
    }

    private interface ICellVisitor
    {
        bool Visit(int x, int y);
    }

    private struct FuncCellVisitor : ICellVisitor
    {
        private readonly Func<int, int, bool> _fn;
        public FuncCellVisitor(Func<int, int, bool> fn) => _fn = fn;
        public bool Visit(int x, int y) => _fn == null || _fn(x, y);
    }

    private struct FuncFireCellReader : IFireCellReader
    {
        private readonly Func<int, int, FireCell> _fn;
        public FuncFireCellReader(Func<int, int, FireCell> fn) => _fn = fn;
        public FireCell Read(int x, int y) => _fn != null ? _fn(x, y) : FireCell.Clear;
    }

    private struct LineShutVisitor<TReader> : ICellVisitor where TReader : struct, IFireCellReader
    {
        public TReader Reader;
        public int MyX, MyY, TX, TY;
        public bool Hit;
        public int HX, HY;
        public FireCell Why;

        public bool Visit(int x, int y)
        {
            if (x == MyX && y == MyY || x == TX && y == TY) return true;
            var c = Reader.Read(x, y);
            if (c != FireCell.Clear) { Hit = true; HX = x; HY = y; Why = c; return false; }
            return true;
        }
    }

    // Shared zero-allocation DDA traversal (cell = floor(p + 0.5)), visiting both cells at an exact corner.
    private static void WalkCells<TVisitor>(float ax, float ay, float bx, float by, ref TVisitor visitor)
        where TVisitor : struct, ICellVisitor
    {
        float qx = ax + 0.5f, qy = ay + 0.5f, rx = bx + 0.5f, ry = by + 0.5f;
        int x = (int)Math.Floor(qx), y = (int)Math.Floor(qy), ex = (int)Math.Floor(rx), ey = (int)Math.Floor(ry);
        float dx = rx - qx, dy = ry - qy;
        int sx = dx > 0f ? 1 : dx < 0f ? -1 : 0, sy = dy > 0f ? 1 : dy < 0f ? -1 : 0;
        float tdx = sx != 0 ? 1f / Math.Abs(dx) : float.PositiveInfinity, tdy = sy != 0 ? 1f / Math.Abs(dy) : float.PositiveInfinity;
        float tmx = sx > 0 ? (x + 1 - qx) * tdx : sx < 0 ? (qx - x) * tdx : float.PositiveInfinity;
        float tmy = sy > 0 ? (y + 1 - qy) * tdy : sy < 0 ? (qy - y) * tdy : float.PositiveInfinity;
        if (!visitor.Visit(x, y)) return;
        for (int guard = 0; guard < 256 && (x != ex || y != ey); guard++)
        {
            if (Math.Abs(tmx - tmy) < 1e-5f)
            {
                if (tmx > 1f) break;
                if (!visitor.Visit(x + sx, y) || !visitor.Visit(x, y + sy)) return;
                x += sx; y += sy; tmx += tdx; tmy += tdy;
            }
            else if (tmx < tmy) { if (tmx > 1f) break; x += sx; tmx += tdx; }
            else { if (tmy > 1f) break; y += sy; tmy += tdy; }
            if (!visitor.Visit(x, y)) return;
        }
    }

    // Visits every cell crossed by the segment (cell = floor(p + 0.5)); visit returns false to stop early.
    public static void Cells(float ax, float ay, float bx, float by, Func<int, int, bool> visit)
    {
        var v = new FuncCellVisitor(visit);
        WalkCells(ax, ay, bx, by, ref v);
    }

    // Zero-allocation DDA line check; returns true with the first shut cell (skipping my cell and target cell).
    public static bool LineShut<TReader>(float ax, float ay, float bx, float by, int myX, int myY, int tX, int tY, ref TReader reader, out int hx, out int hy, out FireCell why)
        where TReader : struct, IFireCellReader
    {
        var v = new LineShutVisitor<TReader> { Reader = reader, MyX = myX, MyY = myY, TX = tX, TY = tY };
        WalkCells(ax, ay, bx, by, ref v);
        reader = v.Reader;
        hx = v.HX; hy = v.HY; why = v.Why;
        return v.Hit;
    }

    // the first shut cell of one line (my cell and the target's left out); false: clear
    public static bool LineShut(float ax, float ay, float bx, float by, int myX, int myY, int tX, int tY, Func<int, int, FireCell> cell, out int hx, out int hy, out FireCell why)
    {
        var reader = new FuncFireCellReader(cell);
        return LineShut(ax, ay, bx, by, myX, myY, tX, tY, ref reader, out hx, out hy, out why);
    }
    public static string CellWord(FireCell c) => c == FireCell.Wall ? "wall" : c == FireCell.Door ? "door" : c == FireCell.Object ? "object" : c == FireCell.Unread ? "unread" : c == FireCell.Learned ? "learned" : "clear";

    // ---- 4.1 · 4.2: the line from me to the target
    public static FireLineOut FireLine(float meX, float meY, float foeX, float foeY, Func<int, int, FireCell> cell, IReadOnlyList<FireBody> bodies, CombatScriptParams P)
    {
        var o = new FireLineOut { Why = "" };
        float tx = foeX - meX, ty = foeY - meY, len = (float)Math.Sqrt(tx * tx + ty * ty);
        int myX = CellOf(meX), myY = CellOf(meY), fX = CellOf(foeX), fY = CellOf(foeY);
        if (len < 1e-3f) { o.Open = true; o.Wide = true; return o; }
        float ux = tx / len, uy = ty / len, nx = -uy, ny = ux, reach = Math.Max(0f, len - P.TargetPad);
        float ex = meX + ux * reach, ey = meY + uy * reach;
        if (LineShut(meX, meY, ex, ey, myX, myY, fX, fY, cell, out int hx, out int hy, out var why)) { o.BlockX = hx; o.BlockY = hy; o.Why = CellWord(why); return o; }
        if (bodies != null)
            foreach (var b in bodies)
            {
                float bx = b.X - meX, by = b.Y - meY, along = bx * ux + by * uy;
                if (along <= 0.3f || along >= len - 0.3f) continue;
                float perp = Math.Abs(bx * nx + by * ny);
                if (b.Kind == FireBodyKind.Enemy) { if (perp <= P.FireEnemyPad) o.EnemyBetween = true; continue; }
                if (b.Kind == FireBodyKind.Player && !P.FirePvp) continue;
                if (perp > P.FireBodyPad) continue;
                o.BlockX = CellOf(b.X); o.BlockY = CellOf(b.Y); o.Why = (b.Kind == FireBodyKind.Creature ? "creature:" : "body:") + (b.Name ?? "?");
                return o;
            }
        o.Open = true;
        float p = P.FireSidePad;
        bool l = LineShut(meX + nx * p, meY + ny * p, ex + nx * p, ey + ny * p, myX, myY, fX, fY, cell, out _, out _, out _);
        bool r = LineShut(meX - nx * p, meY - ny * p, ex - nx * p, ey - ny * p, myX, myY, fX, fY, cell, out _, out _, out _);
        o.Wide = !l && !r; o.SideShut = !o.Wide;
        return o;
    }

    // a cell function with the fight's learned blocks over it
    public static Func<int, int, FireCell> WithLearned(Func<int, int, FireCell> cell, FireMemory m, float now)
        => (x, y) => m != null && m.Learned.Count > 0 && m.IsLearned(x, y, now) ? FireCell.Learned : cell != null ? cell(x, y) : FireCell.Clear;

    // ---- design-2c 5.2-2: the shot gate — a shot may start when the enemy's next wind-up cannot start sooner than this (seconds
    // from the shot's start). The way out when the wind-up is seen L into the shot: StartDelay + (zone − dist) / Walk + KBow × (ShotLen − L)
    // must fit into wind-up + VictimHitDelay with Margin + GatePad to spare (AICombatBody.StrikeGate with ShotLen and KBow).
    public static float ShotGate(float dist, float zone, float anticipation, CombatScriptParams P)
    {
        float spare = Math.Max(0f, anticipation) + P.VictimHitDelay - P.StartDelay - Math.Max(0f, zone - dist) / P.Walk - P.Margin - P.GatePad;
        if (P.KBow < 0.05f) return spare >= 0f ? -1f : P.ShotLen;
        return P.ShotLen - spare / P.KBow;
    }
    // the seconds until its next wind-up can start: the later of its cooldown (AICombatScript.NextTellIn) and its walk to its start
    // range; -1 unknown (its cooldown not read and it is already within reach). src says which.
    public static float NextThreat(in CombatFoeRead r, float dist, float reach, float chase, out string src, out bool walking)
    {
        float next = AICombatScript.NextTellIn(r, out src);
        float come = dist > reach && chase > 0f ? (dist - reach) / chase : 0f;
        walking = come > 0f && come >= next;
        if (walking) { src = "approach"; return come; }
        return next;
    }

    // ---- R1 실기 결함 1: one shot's window — its health drop on the target falls in [at + press, at + ShotWindow]
    public static float ShotWindow(float dist, CombatScriptParams P) => P.FirePressSeconds + Math.Max(0f, dist) / Math.Max(1f, P.FireArrowSpeed) + P.ShotHitPad;
    // the shot a drop of the target's health at `now` belongs to: the oldest whose projectile named the target and has no drop yet, else the
    // oldest with no drop yet whose window holds now; -1 none (another's hit — a mate's, the host's — or a late one)
    public static int DropShot(IReadOnlyList<(float at, float dist, bool hitTarget, int dmg)> shots, float now, CombatScriptParams P)
    {
        if (shots == null) return -1;
        for (int k = 0; k < shots.Count; k++) if (shots[k].hitTarget && shots[k].dmg <= 0 && now >= shots[k].at) return k;
        for (int k = 0; k < shots.Count; k++)
        {
            var s = shots[k];
            if (s.dmg > 0) continue;
            if (now >= s.at + P.FirePressSeconds - 0.05f && now <= s.at + ShotWindow(s.dist, P) + 1e-4f) return k;
        }
        return -1;
    }
    // a shot is over: its projectile gone, or (not found) its window + the fate's wait past
    public static bool ShotOver(bool found, bool gone, float at, float dist, float now, CombatScriptParams P)
        => found ? gone : now - at > ShotWindow(dist, P) + P.ShotFateSeconds;
    // R1 실기 결함 4: the tiles the recoil needs open behind me (∝ recoilForce; the musket 1.0 → 1.0 + 0.3)
    public static float RecoilNeed(float recoil, CombatScriptParams P) => P.RecoilTilesPerForce * Math.Max(0f, recoil) + P.RecoilPad;

    // ---- R0 5절: the recoil (the musket) pushes me back along −aim; fired only with that much + pad open behind me
    public static bool RecoilClear(CombatGround g, float meX, float meY, float aimX, float aimY, float recoil, CombatScriptParams P)
    {
        if (recoil <= 0f || g == null || !g.Built) return true;
        float l = (float)Math.Sqrt(aimX * aimX + aimY * aimY);
        if (l < 1e-5f) return true;
        float need = RecoilNeed(recoil, P);
        float stepped = (float)Math.Floor(need / 0.25f + 1e-4f) * 0.25f;   // FreeRun walks in 0.25-tile steps
        return g.FreeRun(meX, meY, -aimX / l, -aimY / l, need + 0.25f) >= stepped - 1e-3f;
    }

    // ---- 3.3 J: a shot at a jump kind starts only while its air is more than StopBeforeAir away (the shot slows the walk ShotLen)
    public static bool JumpShotOk(CombatJumpPhase phase, float windupLeft, JumpProfile J)
    {
        if (phase == CombatJumpPhase.Air) return false;
        if (phase == CombatJumpPhase.Windup) return windupLeft >= 0f && windupLeft > J.StopBeforeAir;
        return true;
    }

    // ---- design-2c 8.1: one shot's fate. hitTarget / hitOther: what its lastHitEnemy named (other: the kind of the thing hit);
    // endShut: it ended with no hit within 0.6 tiles of a shut cell or body; drop: the target's health fell within its flight + 0.3 s
    // (the same tick's enemy + wall leaves lastHitEnemy empty — design-2c 2절); read: the projectile was found at all
    public static CombatShotFate ShotFateOf(bool read, bool hitTarget, string hitOther, bool endShut, bool drop)
    {
        if (hitTarget) return CombatShotFate.Hit;
        if (!string.IsNullOrEmpty(hitOther))
            return hitOther == "enemy" ? CombatShotFate.OtherEnemy : hitOther == "player" ? CombatShotFate.OtherPlayer : hitOther == "creature" ? CombatShotFate.OtherCreature : CombatShotFate.OtherObject;
        if (drop) return CombatShotFate.Hit;
        if (!read) return CombatShotFate.Unread;
        return endShut ? CombatShotFate.Stopped : CombatShotFate.Lost;
    }
    public static string FateWord(CombatShotFate f)
        => f == CombatShotFate.Hit ? "hit" : f == CombatShotFate.OtherEnemy ? "other:enemy" : f == CombatShotFate.OtherPlayer ? "other:player" : f == CombatShotFate.OtherCreature ? "other:creature" : f == CombatShotFate.OtherObject ? "other:object" : f == CombatShotFate.Stopped ? "stopped" : f == CombatShotFate.Lost ? "lost" : "unread";

    // design-2c 8.2-2 · 3: after a shot's fate. A hit clears the run; a miss from the same place (1 tile) counts on — at MissStopShots:
    // a stopped one in the run → its stop cell is a learned block (LearnedBlockSeconds); lost (or unread) only → ShootMax − ShootMaxShrink
    // (not under ShootMaxFloor). Returns "" or what changed ("learned (x,y)" / "shootMax 8").
    public static string AfterShot(FireMemory m, CombatShotFate f, float meX, float meY, int stopX, int stopY, float now, CombatScriptParams P)
    {
        if (f == CombatShotFate.Hit || f == CombatShotFate.OtherEnemy) { m.MissRun = 0; m.MissStopped = false; m.HasStop = false; return ""; }   // another enemy hit: the line was open
        float dx = meX - m.MissX, dy = meY - m.MissY;
        if (m.MissRun == 0 || dx * dx + dy * dy > 1f) { m.MissRun = 0; m.MissStopped = false; m.HasStop = false; m.MissX = meX; m.MissY = meY; }
        m.MissRun++;
        if (f == CombatShotFate.Stopped || f == CombatShotFate.OtherObject || f == CombatShotFate.OtherCreature) { m.MissStopped = true; m.HasStop = true; m.StopX = stopX; m.StopY = stopY; }
        if (m.MissRun < P.MissStopShots) return "";
        m.MissRun = 0;
        if (m.HasStop) { m.Learned.Add((m.StopX, m.StopY, now + P.LearnedBlockSeconds)); m.Blocks++; m.HasStop = false; m.MissStopped = false; return $"learned ({m.StopX},{m.StopY})"; }
        float max = Math.Max(P.ShootMaxFloor, m.Max(P) - P.ShootMaxShrink);
        if (max < m.Max(P) - 1e-3f) { m.ShootMax = max; m.Shrinks++; return $"shootMax {max:0.#}"; }
        return "";
    }

    // ---- 4.3 at the take: the weapon of the fight. rangedOn: the switch; unreachable: I cannot walk to it (its reach kind is not Open /
    // Door) and the line is open (row 1: ranged, no swap); else the melee weapon (rows 2 · 9 · 11 — R2 brings 'ranged first'); else the
    // ranged one for the kinds R1 has a body for (row 10: ② a melee kind, ⑦b a jump kind with the landing dodged, ⑦r a straight shooter
    // with its shot side-stepped); else None (P2's flight: ③ nothing, ④ magic only, ⑦a a charger — R2)
    public static CombatWeaponMode TakeMode(CombatFightCategory c, bool hasMelee, bool hasRanged, bool unreachable, bool lineOpen, bool rangedOn, out string why)
    {
        bool body = c == CombatFightCategory.Melee1 || c == CombatFightCategory.RangedOnly || c == CombatFightCategory.Jump || c == CombatFightCategory.Ranged;
        if (rangedOn && hasRanged && unreachable && lineOpen && body) { why = "unreachable"; return CombatWeaponMode.Ranged; }
        if (hasMelee) { why = "melee"; return CombatWeaponMode.Melee; }
        if (rangedOn && hasRanged && c != CombatFightCategory.Melee1 && body) { why = "rangedOnly"; return CombatWeaponMode.Ranged; }
        why = !hasRanged ? "noRanged" : !rangedOn ? "rangedOff" : "noBody:" + AICombatHandoff.Word(c);
        return CombatWeaponMode.None;
    }

    // 검수 r1-1 S4: the way that opened to an enemy taken as unreachable is short enough for the melee body (steps < 0: not known → no)
    public static bool ReachNear(int steps, float dist, CombatScriptParams P) => steps >= 0 && steps <= P.ReachSwitchFactor * Math.Max(0f, dist) + P.ReachSwitchPad + 1e-4f;

    // design-2c 8.2-4: shooting RangedStuckSeconds with no damage on the target (sinceDamage: seconds since its health last fell, or
    // since the first shot of this stretch)
    public static bool RangedStuck(int shots, float sinceDamage, CombatScriptParams P) => shots > 0 && sinceDamage >= P.RangedStuckSeconds;

    // ==== 원거리 R2 ====
    // design-2c 5.5 (검수 중-3): the distance to change to the melee weapon — its start range + its walk during the swap's wait (R0 M6: the
    // common attack cooldown after the shot) and the rest of the running shot's slow-down, + SwitchPad
    public static float SwitchTiles(float shotRest, float sinceShot, float chase, float reach, CombatScriptParams P)
        => Math.Max(0f, reach) + Math.Max(0f, chase) * (SwapSeconds(sinceShot, P) + Math.Max(0f, shotRest)) + P.SwitchPad;
    // a new shot only when, at its slow-down's end, the change is still in time: d − chase × ShotLen ≥ SwitchTiles(0) (the shot just fired)
    public static float FirstShotMin(float chase, float reach, CombatScriptParams P) => SwitchTiles(0f, 0f, chase, reach, P) + Math.Max(0f, chase) * P.ShotLen;
    // the change to melee now ("" none): within SwitchTiles of the running shot; the line shut with it within LineShutSwitchTiles; cornered
    public static string ToMeleeWhy(float d, float shotRest, float sinceShot, float chase, float reach, bool lineOpen, bool cornered, CombatScriptParams P)
    {
        if (d <= SwitchTiles(shotRest, sinceShot, chase, reach, P)) return "close:" + d.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        if (!lineOpen && d <= P.LineShutSwitchTiles) return "lineShut";
        if (cornered) return "cornered";
        return "";
    }
    // R2 검수 B1: a melee change for these reasons is not undone in the fight (the reason stays: the corner, the worn / gone weapon,
    // no progress, the line, a charger, no room in the hotbar, the way opened) — careful or E1 would flip the hand every frame
    public static bool NoBackAfter(string meleeWhy)
    {
        if (string.IsNullOrEmpty(meleeWhy)) return false;
        foreach (var w in new[] { "cornered", "durability", "gone", "noProgress", "lineShut", "charge", "bag-no-room", "reach", "stall" })
            if (meleeWhy.StartsWith(w, StringComparison.Ordinal)) return true;
        return false;
    }
    // R2 검수 B1: the melee hand back to the ranged one — a reason (careful / E1), the ranged weapon usable (a candidate not worn), the last
    // melee change not one that stays, at most MaxSwitchBacks a fight, and SwitchBackSeconds since the hand last changed
    public static bool BackOk(bool reason, bool armOk, string meleeWhy, int backs, float sinceSwap, CombatScriptParams P)
        => reason && armOk && !NoBackAfter(meleeWhy) && backs < P.MaxSwitchBacks && sinceSwap >= P.SwitchBackSeconds - 1e-4f;
    // ⑥r (design 3.1판 3.6, I2): BackOk without the reason test — the many body's reopen is its own reason ("many-corner" is no NoBackAfter word)
    public static bool ManyBackOk(bool armOk, int backs, float sinceSwap, CombatScriptParams P)
        => armOk && backs < P.MaxSwitchBacks && sinceSwap >= P.SwitchBackSeconds - 1e-4f;
    // R2 검수 S2: first mode under FirstShotMin and the enemy not StallGain nearer for StallSeconds — it stopped there: melee
    public static bool Stalled(float underSince, float now, float distThen, float dist, CombatScriptParams P)
        => underSince >= 0f && now - underSince >= P.StallSeconds && dist > distThen - P.StallGain;
    // R2 실기 결함 1: a window shot reaches it before the window ends (the press + its flight + a tick)
    public static bool WindowLeftOk(float vulnLeft, float dist, CombatScriptParams P) => vulnLeft >= ShotWindow(dist, P) - P.ShotHitPad + 0.05f;
    // R2 실기 결함 4: a shot's stop cell is a learned block only on its own line (perpendicular ≤ StopLineTiles, between me and the target)
    public static bool StopOnLine(float meX, float meY, float tX, float tY, int cx, int cy, CombatScriptParams P)
    {
        float lx = tX - meX, ly = tY - meY, l = (float)Math.Sqrt(lx * lx + ly * ly);
        if (l < 1e-3f) return false;
        float px = cx - meX, py = cy - meY, along = (px * lx + py * ly) / l, perp = Math.Abs(px * ly - py * lx) / l;
        return along > -0.5f && along < l + 0.5f && perp <= P.StopLineTiles;
    }

    // E1: back to the ranged weapon — farther than SwitchBackTiles for SwitchBackSeconds while it comes at me, MaxSwitchBacks a fight; not
    // before the first shot could start there (FirstShotMin)
    public static bool SwitchBack(float d, float farFor, int backs, bool comes, float chase, float reach, CombatScriptParams P)
        => comes && backs < P.MaxSwitchBacks && d > Math.Max(P.SwitchBackTiles, FirstShotMin(chase, reach, P) - 0.5f) && farFor >= P.SwitchBackSeconds;
    // 4.3 row 5: one hit more than the leave's (hitsICanTake ≤ CarefulHits, the leave at 1) — ranged + keeping off
    public static bool Careful(int hitsICanTake, CombatScriptParams P) => hitsICanTake != int.MaxValue && hitsICanTake <= P.CarefulHits;
    // 4.4: KeepMin by its attack — a melee kind its zone + 0.5, a jump kind its start range + 1, a charger 3.0
    public static float KeepMin(bool jump, bool charge, float zone, float jumpRange, CombatScriptParams P)
        => charge ? P.KeepChargeMin : jump ? Math.Max(0f, jumpRange) + P.KeepJumpPad : Math.Max(0f, zone) + P.KeepMinPad;
    // design-2c 5.3: a slow enemy — the distance is kept (its chase ≤ FleeSlowerShare × my walk, not a ranged kind)
    public static bool KeepsOff(float chase, float walk, bool rangedKind, CombatScriptParams P) => !rangedKind && chase > 0f && chase <= P.FleeSlowerShare * walk;

    // 4.3 at the take (R2 — the whole table): the weapon mode of the fight and why
    public struct TakeIn
    {
        public CombatFightCategory Cat; public bool HasMelee, HasRanged, Unreachable, LineOpen, RangedOn;
        public float Dist, Chase, Reach; public bool Slow, Careful, OneSwing;
    }
    public static CombatWeaponMode TakeMode(in TakeIn t, CombatScriptParams P, out string why)
    {
        var c = t.Cat;
        bool body = c == CombatFightCategory.Melee1 || c == CombatFightCategory.RangedOnly || c == CombatFightCategory.Jump || c == CombatFightCategory.Ranged;
        bool ranged = t.RangedOn && t.HasRanged;
        if (ranged && t.Unreachable && t.LineOpen && body) { why = "unreachable"; return CombatWeaponMode.Ranged; }           // row 1
        if (t.HasMelee && t.OneSwing) { why = "oneSwing"; return CombatWeaponMode.Melee; }                                       // row 2
        if (c == CombatFightCategory.Ranged && ranged) { why = "vsRanged"; return CombatWeaponMode.Ranged; }                    // row 8 before 5 (R2 실기 결함 2): against a shooter ranged anyway — careful changes nothing there (no distance change to melee in either); the line says what it is
        if (ranged && t.HasMelee && t.Careful && t.LineOpen && (c == CombatFightCategory.Melee1 || c == CombatFightCategory.Jump)) { why = "careful"; return CombatWeaponMode.Ranged; }   // row 5
        if (c == CombatFightCategory.Charge) { if (t.HasMelee) { why = "charge"; return CombatWeaponMode.Melee; } if (ranged) { why = "charge"; return CombatWeaponMode.Ranged; } }   // row 6: the charge body (Keep shots; the window with the melee weapon)
        if (c == CombatFightCategory.Jump && t.HasMelee) { why = "melee"; return CombatWeaponMode.Melee; }                      // row 7 (E5)
        if (c == CombatFightCategory.Ranged && ranged) { why = "vsRanged"; return CombatWeaponMode.Ranged; }                    // row 8
        if (c == CombatFightCategory.Melee1 && ranged && t.HasMelee)                                                             // row 9 (+ 5.3)
        {
            if (t.Slow && t.LineOpen) { why = "keep"; return CombatWeaponMode.Ranged; }
            if (t.LineOpen && t.Dist >= FirstShotMin(t.Chase, t.Reach, P)) { why = "first"; return CombatWeaponMode.Ranged; }
            why = "first:near"; return CombatWeaponMode.Melee;
        }
        if (t.HasMelee) { why = "melee"; return CombatWeaponMode.Melee; }                                                        // row 11
        if (ranged && body) { why = "rangedOnly"; return CombatWeaponMode.Ranged; }                                               // row 10
        why = !t.HasRanged ? "noRanged" : !t.RangedOn ? "rangedOff" : "noBody:" + AICombatHandoff.Word(c);
        return CombatWeaponMode.None;
    }

    // 4.6: a shot from the charge body. Keep / Leave / Recover: only with ShotLen + the side step + a pad before its next charge's earliest,
    // farther than KeepShotMinTiles, and not while its cap is on (MushroomBrute: maxDamagePerHit — a shot out of the window deals 1); no melee
    // weapon: its window (Close / Punish) is shot standing. A dodge (Side / Back / Hold), its wind-up or charge: no shot. stand: no walk.
    public static bool CommitShot(CommitBodyState s, ChargeView v, float d, bool hasMelee, bool lineOpen, float shootMax, CombatScriptParams P, out bool stand, out string why)
    {
        stand = false; why = "";
        if (v == null) { why = "unread"; return false; }
        if (s == CommitBodyState.Side || s == CommitBodyState.Back || s == CommitBodyState.Hold || v.phase == ChargePhase.Anticipation || v.phase == ChargePhase.Charging) { why = "dodge"; return false; }
        if (s == CommitBodyState.Close || s == CommitBodyState.Punish)
        {
            bool vulnWindow = v.capKnown && v.capOff && v.phase == ChargePhase.Vulnerable;
            if (hasMelee)
            {
                if (s == CommitBodyState.Punish || vulnWindow) { why = "melee"; return false; }
            }
            else
            {
                stand = true;
                if (v.phase == ChargePhase.Vulnerable && v.capKnown && !WindowLeftOk(v.vulnLeft, d, P)) { why = "windowEnd"; return false; }   // R2 실기 결함 1
                if (!lineOpen) { why = "line"; return false; }
                if (d > shootMax) { why = "far"; return false; }
                return true;
            }
        }
        if (s == CommitBodyState.Relocate) { why = "relocate"; return false; }
        if (v.capKnown && !v.capOff) { why = "capOn"; return false; }
        if (v.phase == ChargePhase.Vulnerable && v.capKnown && !WindowLeftOk(v.vulnLeft, d, P)) { why = "windowEnd"; return false; }   // R2 실기 결함 1: it would land after the window
        float earliest = v.phase == ChargePhase.Vulnerable ? v.vulnLeft + P.ChargeCooldown : v.phase == ChargePhase.Recover ? v.recoverLeft + P.ChargeCooldown : v.phase == ChargePhase.Ready ? v.cooldownLeft : -1f;
        if (earliest < 0f || earliest < P.ShotLen + P.KeepShotSide + P.KeepShotPad) { why = "soon"; return false; }
        if (d < P.KeepShotMinTiles) { why = "near"; return false; }
        if (!lineOpen) { why = "line"; return false; }
        if (d > shootMax) { why = "far"; return false; }
        return true;
    }

    // design-2c 6: a cell to shoot from when the line is shut — within LineSeekSteps walk-map steps (4-neighbour) of mine, the line open from
    // it (lineFrom: the cell's centre), KeepMin ≤ its distance ≤ ShootMax, not within zone + LineSeekZonePad of the foe (the cell nor the way);
    // the fewest steps, then the farther from the foe. false: none
    public static bool FindLineSpot(CombatGround g, float meX, float meY, float foeX, float foeY, float zone, float keepMin, float shootMax, Func<float, float, bool> lineFrom, CombatScriptParams P, out int sx, out int sy, out int steps, Func<int, int, bool> cellOk = null)
        => FindLineSpot(g, meX, meY, foeX, foeY, zone, keepMin, shootMax, lineFrom, P, out sx, out sy, out steps, out _, out _, cellOk);

    // Same BFS line-spot search, also returning the verified first walkable step cell along the BFS path.
    public static bool FindLineSpot(CombatGround g, float meX, float meY, float foeX, float foeY, float zone, float keepMin, float shootMax, Func<float, float, bool> lineFrom, CombatScriptParams P, out int sx, out int sy, out int steps, out int firstX, out int firstY, Func<int, int, bool> cellOk = null)
    {
        sx = 0; sy = 0; steps = -1; firstX = 0; firstY = 0;
        if (g == null || !g.Built || lineFrom == null) return false;
        int mx = CombatGround.TileOf(meX), my = CombatGround.TileOf(meY);
        var seen = new HashSet<(int, int)> { (mx, my) };
        var ring = new List<(int x, int y, int fx, int fy)> { (mx, my, mx, my) };
        int[] dx = { 1, -1, 0, 0 }, dy = { 0, 0, 1, -1 };
        float avoid = Math.Max(0f, zone) + P.LineSeekZonePad;
        for (int s = 1; s <= P.LineSeekSteps; s++)
        {
            var next = new List<(int x, int y, int fx, int fy)>();
            foreach (var (x, y, fx, fy) in ring)
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + dx[k], ny = y + dy[k];
                    if (!seen.Add((nx, ny)) || !g.IsOpen(nx, ny) || (cellOk != null && !cellOk(nx, ny))) continue;
                    float fd = (float)Math.Sqrt((nx - foeX) * (nx - foeX) + (ny - foeY) * (ny - foeY));
                    if (fd < avoid) continue;
                    next.Add((nx, ny, s == 1 ? nx : fx, s == 1 ? ny : fy));
                }
            float best = -1f;
            foreach (var (x, y, fx, fy) in next)
            {
                float fd = (float)Math.Sqrt((x - foeX) * (x - foeX) + (y - foeY) * (y - foeY));
                if (fd < keepMin || fd > shootMax || fd <= best) continue;
                if (!lineFrom(x, y)) continue;
                best = fd; sx = x; sy = y; steps = s; firstX = fx; firstY = fy;
            }
            if (steps > 0) return true;
            ring = next;
        }
        return false;
    }

    // R2 (R0 M6, kept here with its numbers): the bow → sword swap's wait — the common attack cooldown min(cooldown, 0.5) after a shot
    public static float SwapSeconds(float sinceShot, CombatScriptParams P) => Math.Max(P.SwapMinSeconds, P.SwapCommonCooldown - Math.Max(0f, sinceShot));
}
