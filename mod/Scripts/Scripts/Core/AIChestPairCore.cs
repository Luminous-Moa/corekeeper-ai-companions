using System;
using System.Collections.Generic;

// ChestPairBook: a remembered chest (kind, tile) paired with the game entity that stands for it. A pair is kept while the
// entity is still that chest (valid). A missing or broken pair is looked up again by one scan of the world's chests, which
// pairs every valid chest it sees (two on one kind and tile: the nearer one, by the distance the scan gives); the scan runs
// at most once a frame, so a chest that is not in the world stays unpaired for the rest of that frame. Another world clears
// the book.
public sealed class ChestPairBook<TEntity> where TEntity : struct
{
    public delegate bool Valid(TEntity entity, int kind, int x, int y);
    public delegate void Put(int kind, int x, int y, TEntity entity, float dist);
    public delegate void Scan(Put put);

    readonly Dictionary<(int kind, int x, int y), TEntity> _pairs = new Dictionary<(int, int, int), TEntity>();
    readonly Dictionary<(int kind, int x, int y), float> _dist = new Dictionary<(int, int, int), float>();
    readonly Put _put;
    Valid _scanValid;
    object _world;
    int _scanFrame = int.MinValue;
    public int Scans { get; private set; }   // world scans since the start (the tests count them)
    public int Count => _pairs.Count;

    public ChestPairBook()
    {
        _put = (k, x, y, e, d) =>
        {
            if (_scanValid != null && !_scanValid(e, k, x, y)) return;
            var key = (k, x, y);
            if (_dist.TryGetValue(key, out float had) && had <= d) return;
            _pairs[key] = e; _dist[key] = d;
        };
    }

    public bool Find(object world, int frame, int kind, int x, int y, Valid valid, Scan scan, out TEntity entity)
    {
        if (!ReferenceEquals(world, _world)) { _world = world; _pairs.Clear(); _scanFrame = int.MinValue; }
        var key = (kind, x, y);
        if (_pairs.TryGetValue(key, out entity))
        {
            if (valid(entity, kind, x, y)) return true;
            _pairs.Remove(key);
        }
        entity = default;
        if (_scanFrame == frame) return false;
        _scanFrame = frame; Scans++;
        _pairs.Clear(); _dist.Clear();
        _scanValid = valid;
        try { scan(_put); } finally { _scanValid = null; _dist.Clear(); }
        return _pairs.TryGetValue(key, out entity);
    }
    public void Clear() { _pairs.Clear(); _dist.Clear(); _world = null; _scanFrame = int.MinValue; }
}

// AIChestMatch: the first known chest whose visible chest is the asked one. Only the memories of its kind and tile are asked
// (any: every memory, for no entity) — a memory of another kind or tile never has that chest as its visible one.
public static class AIChestMatch
{
    public static T First<T>(List<T> known, bool any, Func<T, bool> sameKindTile, Func<T, bool> visibleIsIt) where T : class
    {
        foreach (var x in known) if ((any || sameKindTile(x)) && visibleIsIt(x)) return x;
        return null;
    }
}

// ChestPickCache: while a pick (one choice of chest moves or chest rows) is open, the visible-chest list of that world and
// member is made once and every ask inside the pick gets it. Picks nest; an inner pick of another world or member does not
// use it. Visible(kind, tile, own) answers as the first view of the list with that kind and tile (and owned, when own),
// read from an index made once per pick.
public sealed class ChestPickCache<TView> where TView : class
{
    public delegate (int kind, int x, int y) KeyOf(TView view);
    public delegate bool Owned(TView view);

    int _depth, _foreign;
    object _world; long _who;
    List<TView> _list;
    Dictionary<(int, int, int), TView> _firstAny, _firstOwned;
    public int Builds { get; private set; }   // lists made since the start (the tests count them)

    public bool Open => _depth > 0 && _foreign == 0;

    // returns whether this pick is a foreign one (another world or member inside an open pick): pass it back to Exit
    public bool Enter(object world, long who)
    {
        if (_depth == 0) { _world = world; _who = who; _list = null; _firstAny = _firstOwned = null; _depth = 1; return false; }
        if (ReferenceEquals(world, _world) && who == _who) { _depth++; return false; }
        _foreign++; return true;
    }
    public void Exit(bool foreign)
    {
        if (foreign) { if (_foreign > 0) _foreign--; return; }
        if (_depth > 0 && --_depth == 0) { _list = null; _firstAny = _firstOwned = null; _world = null; }
    }
    public bool Serves(object world, long who) => Open && ReferenceEquals(world, _world) && who == _who;

    // the pick's list (made with build at the first ask); null when no pick of this world and member is open
    public List<TView> List(object world, long who, Func<List<TView>> build)
    {
        if (!Serves(world, who)) return null;
        if (_list == null) { _list = build(); Builds++; }
        return _list;
    }
    public bool TryVisible(object world, long who, Func<List<TView>> build, KeyOf keyOf, Owned owned, int kind, int x, int y, bool own, out TView view)
    {
        view = null;
        var list = List(world, who, build);
        if (list == null) return false;
        if (_firstAny == null)
        {
            _firstAny = new Dictionary<(int, int, int), TView>(); _firstOwned = new Dictionary<(int, int, int), TView>();
            foreach (var v in list)
            {
                var k = keyOf(v);
                if (!_firstAny.ContainsKey(k)) _firstAny[k] = v;
                if (!_firstOwned.ContainsKey(k) && owned(v)) _firstOwned[k] = v;
            }
        }
        (own ? _firstOwned : _firstAny).TryGetValue((kind, x, y), out view);
        return true;
    }
}
