// AIWayMemory.Danger — the one door of every place a member stays away from because it was in danger there. A place inside the main
// base is never kept, whoever notes it, and one the base has grown over is let go. Unity-free (core-tests WM-D). Not saved.
//
//   fled     a flight or a down in a fight (NoteFlight / NoteDown, Core/AIWayMemory.Fled.cs): every way the code chooses, 8 tiles.
//   pushed   pushed back outside a fight on a far walk (NotePushed): the far exploration's ways only, as its blocked spots.
//   fight    the last place of a fight (NoteFight): the gathering's targets in the danger state only.
// How long and how wide each holds is its reader's; whether a place is in the main base is asked here (InBase) and nowhere else.
using System;
using System.Collections.Generic;

public sealed partial class AIWayMemory
{
    public Func<float, float, bool> InMain;   // whether a place is inside the main base (null: none known)
    public Func<float, float, int, bool> InMainWithin;
    public bool NearBase(float x, float y, float marginTiles)
        => InMainWithin != null && InMainWithin(x, y, Math.Max(0, (int)Math.Ceiling(marginTiles)));
    public bool InBase(float x, float y) => InMain != null && InMain(x, y);
    // a destination inside the main base or touching it: a walk to an object ends beside it, so the object's tile and the tile stood on answer alike
    public bool Home(float x, float y)
    {
        if (InMain == null) return false;
        for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) if (InMain(x + dx, y + dy)) return true;
        return false;
    }

    readonly List<FarBlock> _pushed = new List<FarBlock>();
    bool _fightKept; float _fightAt = -999f, _fightX, _fightY;

    // blocked: the far walk's own blocked spots, counted with these for how far a repeated one grows. null: in the main base, not kept
    public FarBlock NotePushed(int x, int y, int dir, IReadOnlyList<FarBlock> blocked, float now, long unix)
        => InBase(x, y) ? null : FarExploreRules.AddBlock(_pushed, x, y, dir, true, now, unix, blocked);
    public IReadOnlyList<FarBlock> Pushed(float now)
    {
        FarExploreRules.Forget(_pushed, now);
        _pushed.RemoveAll(b => InBase(b.X, b.Y));
        return _pushed;
    }

    // the later note wins; one inside the main base leaves no place, the one before it included
    public void NoteFight(float at, float x, float y)
    {
        if (!(at > _fightAt)) return;
        _fightAt = at; _fightKept = !InBase(x, y);
        _fightX = _fightKept ? x : 0f; _fightY = _fightKept ? y : 0f;
    }
    // the place of a fight within the last seconds whose foes were not all seen dead (allKilledAt: when a fight last ended so)
    public bool FightPlace(float now, float within, float allKilledAt, out float x, out float y)
    {
        x = _fightX; y = _fightY;
        if (_fightKept && InBase(x, y)) _fightKept = false;   // the base grew over it
        return _fightKept && now - _fightAt < within && allKilledAt < _fightAt - 1f;
    }

    void DropDanger() { _pushed.Clear(); _fightKept = false; _fightAt = -999f; }
}
