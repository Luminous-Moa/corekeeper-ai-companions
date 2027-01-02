// AICombatGround — 전투 스크립트 1b-1: the walk map (design 2.2 "걷는 칸 지도", carry-1b 7). Unity-free (core-tests CSM).
// The 1a walk asked AIEdge.DirectStepOk for every direction on every frame, which makes a tile reader (an entity query) and a
// door query each time. This is one read of the cells around me — open = a walkable tile AND no object on it AND no shut
// door — kept until 0.25 s are over or my tile changes; a step is then checked against it, and a step that is refused says
// which cell and why (the 1a measure could not tell why half of its straight walks were turned aside).
// Cells are the game's tiles: the tile of a position is its rounded coordinates (AIBody.TileOf).
using System;

public sealed class CombatGround
{
    public const byte Open = 0, Tile = 1, Object = 2, Door = 3, Outside = 4;   // why a cell is not open (Outside: beyond the map)
    public readonly int Half;
    public int Cx, Cy; public float At = -999f; public bool Built; public int Builds;
    public int Fails; public bool LastFailed;   // reads that failed (the map before them stays); the last read was one of them
    readonly byte[] _c, _tmp; readonly int _n;
    // P2 (전투 전종 설계 3.8): the slow cells — walkable, but the walk is slower there (slime floor, shallow water). A layer of its
    // own: the open / closed answer of a cell (StepOk, FreeRun) is the same as before, the jump body weighs a slow cell
    readonly bool[] _slow, _slowTmp;
    readonly bool[] _shut, _shutTmp;
    readonly bool[] _dmgFloor, _dmgFloorTmp;
    readonly bool[] _natFloor, _natFloorTmp;
    public int NaturalFloorCount { get; private set; }
    public int SlowCount { get; private set; }
    public int DamageFloorCount { get; private set; }

    public delegate void CellReader(int tx, int ty, out byte cell, out bool slow, out bool lineShut, out bool damageFloor);

    public delegate void CellReaderEx(int tx, int ty, out byte cell, out bool slow, out bool lineShut, out bool damageFloor, out bool naturalFloor);

    public CombatGround(int half = 7)
    {
        Half = Math.Max(1, half);
        _n = 2 * Half + 1;
        _c = new byte[_n * _n];
        _tmp = new byte[_n * _n];
        _slow = new bool[_n * _n];
        _slowTmp = new bool[_n * _n];
        _shut = new bool[_n * _n];
        _shutTmp = new bool[_n * _n];
        _dmgFloor = new bool[_n * _n];
        _dmgFloorTmp = new bool[_n * _n];
        _natFloor = new bool[_n * _n];
        _natFloorTmp = new bool[_n * _n];
    }

    public static int TileOf(float v) => (int)Math.Round(v);
    public static string WhyWord(byte w) => w == Open ? "open" : w == Tile ? "tile" : w == Object ? "object" : w == Door ? "door" : "outside";

    // read again when nothing was read, my tile changed or `seconds` are over
    public bool Stale(float x, float y, float now, float seconds) => !Built || TileOf(x) != Cx || TileOf(y) != Cy || now - At >= seconds;

    // cell(x, y) gives Open / Tile / Object / Door for one tile. A read that throws leaves the map as it was (no half-filled
    // map) and the exception goes on to the caller, who calls Failed.
    public void Build(float x, float y, float now, Func<int, int, byte> cell, Func<int, int, bool> slow = null, Func<int, int, bool> lineShut = null, Func<int, int, bool> damageFloor = null, Func<int, int, bool> naturalFloor = null)
    {
        int cx = TileOf(x), cy = TileOf(y), ns = 0, nd = 0, nn = 0;
        for (int j = 0; j < _n; j++)
            for (int i = 0; i < _n; i++)
            {
                int tx = cx - Half + i, ty = cy - Half + j;
                int idx = j * _n + i;
                byte c = cell(tx, ty);
                _tmp[idx] = c;
                bool s = slow != null && c == Open && slow(tx, ty);
                _slowTmp[idx] = s; if (s) ns++;
                _shutTmp[idx] = c != Open && (lineShut == null || c == Object || c == Door || lineShut(tx, ty));
                bool d = damageFloor != null && c == Open && damageFloor(tx, ty);
                _dmgFloorTmp[idx] = d; if (d) nd++;
                bool nat = naturalFloor != null && c == Open && naturalFloor(tx, ty);
                _natFloorTmp[idx] = nat; if (nat) nn++;
            }
        Publish(cx, cy, now, ns, nd, nn);
    }

    // Read all layers in one pass and publish only after the entire grid succeeds.
    public void Build(float x, float y, float now, CellReader readCell)
        => BuildLayers(x, y, now, readCell, null);

    public void Build(float x, float y, float now, CellReaderEx readCell)
        => BuildLayers(x, y, now, null, readCell);

    private void BuildLayers(float x, float y, float now, CellReader readCell, CellReaderEx readEx)
    {
        int cx = TileOf(x), cy = TileOf(y), ns = 0, nd = 0, nn = 0;
        for (int j = 0; j < _n; j++)
            for (int i = 0; i < _n; i++)
            {
                int tx = cx - Half + i, ty = cy - Half + j;
                int idx = j * _n + i;
                byte c;
                bool s, sh, d, nat = false;
                if (readEx != null) readEx(tx, ty, out c, out s, out sh, out d, out nat);
                else readCell(tx, ty, out c, out s, out sh, out d);
                _natFloorTmp[idx] = c == Open && nat;
                if (_natFloorTmp[idx]) nn++;
                _tmp[idx] = c;
                bool isSlow = c == Open && s;
                _slowTmp[idx] = isSlow; if (isSlow) ns++;
                _shutTmp[idx] = c != Open && (c == Object || c == Door || sh);
                bool isDmg = c == Open && d;
                _dmgFloorTmp[idx] = isDmg; if (isDmg) nd++;
            }
        Publish(cx, cy, now, ns, nd, nn);
    }

    private void Publish(int cx, int cy, float now, int ns, int nd, int nn)
    {
        Array.Copy(_tmp, _c, _c.Length);
        Array.Copy(_slowTmp, _slow, _slow.Length);
        Array.Copy(_shutTmp, _shut, _shut.Length);
        Array.Copy(_dmgFloorTmp, _dmgFloor, _dmgFloor.Length);
        Array.Copy(_natFloorTmp, _natFloor, _natFloor.Length);
        NaturalFloorCount = nn;
        SlowCount = ns; DamageFloorCount = nd;
        Cx = cx; Cy = cy; At = now; Built = true; Builds++; LastFailed = false;
    }

    public void Invalidate() { At = -999f; Built = false; }

    public bool IsNaturalFloor(int tx, int ty)
    {
        int i = tx - Cx + Half, j = ty - Cy + Half;
        return Built && i >= 0 && j >= 0 && i < _n && j < _n && _natFloor[j * _n + i];
    }
    public bool IsNaturalFloorAt(float x, float y) => IsNaturalFloor(TileOf(x), TileOf(y));

    // a read failed: not tried again before the next period (not on every frame); what was read before stays in use
    public void Failed(float now) { Fails++; LastFailed = true; At = now; }
    // read now? Stale, and after a failed read not before the period is over (also when my tile changed meanwhile)
    public bool ReadDue(float x, float y, float now, float seconds) => LastFailed ? now - At >= seconds : Stale(x, y, now, seconds);

    public byte Cell(int tx, int ty)
    {
        int i = tx - Cx + Half, j = ty - Cy + Half;
        if (!Built || i < 0 || j < 0 || i >= _n || j >= _n) return Outside;
        return _c[j * _n + i];
    }
    public bool IsOpen(int tx, int ty) => Cell(tx, ty) == Open;
    // Returns whether this tile blocks straight shots (false outside the local grid).
    public bool IsLineShut(int tx, int ty)
    {
        int i = tx - Cx + Half, j = ty - Cy + Half;
        if (!Built || i < 0 || j < 0 || i >= _n || j >= _n) return false;
        return _shut[j * _n + i];
    }
    // P2: an open cell where the walk is slower (false outside the map)
    public bool IsSlow(int tx, int ty)
    {
        int i = tx - Cx + Half, j = ty - Cy + Half;
        if (!Built || i < 0 || j < 0 || i >= _n || j >= _n) return false;
        return _slow[j * _n + i];
    }
    public bool IsSlowAt(float x, float y) => IsSlow(TileOf(x), TileOf(y));
    // Returns whether an open tile inflicts step damage (acid slime, fire/burning floor); false outside the grid.
    public bool IsDamageFloor(int tx, int ty)
    {
        int i = tx - Cx + Half, j = ty - Cy + Half;
        if (!Built || i < 0 || j < 0 || i >= _n || j >= _n) return false;
        return _dmgFloor[j * _n + i];
    }
    public bool IsDamageFloorAt(float x, float y) => IsDamageFloor(TileOf(x), TileOf(y));
    public int OpenCount { get { int n = 0; if (Built) foreach (byte b in _c) if (b == Open) n++; return n; } }

    // A step from (x, y) along (dx, dy): the tile `look` ahead must be open; staying on my own tile is always fine (the same
    // test as AIEdge.DirectStepOk, plus the objects). Refused: which tile and why.
    public bool StepOk(float x, float y, float dx, float dy, float look, out int bx, out int by, out byte why)
    {
        bx = 0; by = 0; why = Open;
        float l = (float)Math.Sqrt(dx * dx + dy * dy);
        if (l < 1e-6f) return false;
        int ax = TileOf(x + dx / l * look), ay = TileOf(y + dy / l * look);
        if (ax == TileOf(x) && ay == TileOf(y)) return true;
        byte c = Cell(ax, ay);
        if (c == Open) return true;
        bx = ax; by = ay; why = c;
        return false;
    }

    // How far a straight walk from (x, y) along (dx, dy) stays on open cells (0.25-tile steps, at most max; the map's edge ends it).
    public float FreeRun(float x, float y, float dx, float dy, float max)
    {
        float l = (float)Math.Sqrt(dx * dx + dy * dy);
        if (l < 1e-6f || !Built) return 0f;
        int mx = TileOf(x), my = TileOf(y);
        float run = 0f;
        for (float s = 0.25f; s <= max + 1e-4f; s += 0.25f)
        {
            int tx = TileOf(x + dx / l * s), ty = TileOf(y + dy / l * s);
            if (!(tx == mx && ty == my) && Cell(tx, ty) != Open) break;
            run = s;
        }
        return run;
    }

    // "E 6.5 NE 2.0 N 7.0 …": the free run in the eight directions (for the log: is this place open enough to measure in)
    public string RunsText(float x, float y, float max)
    {
        string[] names = { "E", "NE", "N", "NW", "W", "SW", "S", "SE" };
        float[] dx = { 1, 1, 0, -1, -1, -1, 0, 1 }, dy = { 0, 1, 1, 1, 0, -1, -1, -1 };
        var sb = new System.Text.StringBuilder();
        for (int k = 0; k < 8; k++) { if (k > 0) sb.Append(' '); sb.Append(names[k]).Append(' ').Append(FreeRun(x, y, dx[k], dy[k], max).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)); }
        return sb.ToString();
    }
}
