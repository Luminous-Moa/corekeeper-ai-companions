// AIFarm — the result of a count-less range farm step (where rect / tile, no count): AreaJudge, when it finds the range done, notes
// the step's done tiles (AILife.ConfirmedWork) and the range's tiles not done — empty plots whose ground does not fit the named
// seed (the same cut as AreaAct's, AIFarmSeedGround.Cut, inside the range) and tiles held out after a failure (failure memory). The
// goal's end (AIGoals.EndGoal) reads them as the step result (AreaEnd): none not done — completed (n/n), else blocked (n/m) and the
// plan is held at the step. Tiles already done, outside the range, ground that cannot be tilled and crops still growing are not counted.
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIFarm
{
    sealed class AreaVerdictNow { public AIAreaVerdict Count; public string Basis; public (string tiles, string layers) Ground; }
    // per goal object (a goal is one character's): the last judgement of its range that found it done
    static readonly ConditionalWeakTable<AIGoal, AreaVerdictNow> _areaVerdicts = new ConditionalWeakTable<AIGoal, AreaVerdictNow>();

    static bool InStepRange(int2 t, LifeSelection request, string upper)
    {
        return InWhere(t, request?.Where) && InWhere(t, upper);
    }

    internal sealed class PlantGroundCuts
    {
        public readonly List<(ObjectID seed, List<string> grounds, List<(int x, int y, string ground)> tiles)> Groups
            = new List<(ObjectID, List<string>, List<(int, int, string)>)>();
        public readonly List<(int x, int y, string ground)> Tiles = new List<(int, int, string)>();

        public void Add(ObjectID seed, List<string> grounds, List<(int x, int y, string ground)> tiles)
        {
            if (tiles.Count == 0) return;
            Groups.Add((seed, grounds, tiles));
            Tiles.AddRange(tiles);
        }

        public PlantGroundCuts Within(List<int2> mine)
        {
            var result = new PlantGroundCuts();
            if (mine.Count == 0 || Tiles.Count == 0) return result;
            var visible = new HashSet<int2>(mine);
            foreach (var group in Groups)
                result.Add(group.seed, group.grounds, group.tiles.FindAll(t => visible.Contains(new int2(t.x, t.y))));
            return result;
        }
    }

    static PlantGroundCuts ReadGroundCuts(World w, Entity p, LifeSelection request, Snap snap, List<int2> bare)
    {
        var result = new PlantGroundCuts();
        if (request?.Mode != "plant" || bare == null || bare.Count == 0) return result;
        // The script may have filled Item with its last seed. Only the original goal names a requested seed.
        var goal = request.Goal as AIGoal ?? AIBrain.Goal;
        var item = AIFarmSeedGround.SeedOf(request.Item);
        var specified = goal != null ? goal.item : item;
        if (specified == ObjectID.None && item == ObjectID.None && !AIBrain.FarmScriptInCharge) return result;
        string requested = specified == ObjectID.None ? "" : specified.ToString();
        string fallback = item == ObjectID.None ? "" : item.ToString();
        bool designated = IsDesignatedFarm(request, GoalWhere(request));
        foreach (var group in AIFarmPlotOrder.GroundChecks(snap?.plan, bare, requested, fallback, designated))
        {
            var seed = AIFarmSeedGround.SeedOf(group.Key);
            var cut = AIFarmSeedGround.Cut(w, p, seed, group.Value, out var grounds);
            result.Add(seed, grounds, cut);
        }
        return result;
    }

    // AreaJudge, the range found done: what is done and what is not, and the range's ground.
    static void AreaVerdictNote(World server, AIGoal g, PlantGroundCuts cuts, List<int2> area, List<int2> held, List<int2> rootLeft, string text)
    {
        if (g == null) return;
        var inArea = new HashSet<int2>(area);
        var count = AIAreaVerdict.Of(AILife.ConfirmedWork(g), cuts?.Tiles, held.ConvertAll(t => (t.x, t.y)), (x, y) => inArea.Contains(new int2(x, y)), rootLeft?.ConvertAll(t => (t.x, t.y)));
        _areaVerdicts.Remove(g);
        _areaVerdicts.Add(g, new AreaVerdictNow { Count = count, Basis = text, Ground = AIAreaVerdict.GroundSign(RangeGround(server, area)) });
    }

    // each range tile's ground: the tileset of its tilled layer, else of its ground layer ("-" none) — a root or a crop over it does not change it
    static List<(int x, int y, string ground)> RangeGround(World server, List<int2> area)
    {
        var tr = new AITileReader(server);
        var res = new List<(int x, int y, string ground)>();
        foreach (var t in area)
        {
            string dug = null, ground = null;
            foreach (var l in tr.Layers(t))
            {
                if (dug == null && (l.tileType == TileType.dugUpGround || l.tileType == TileType.wateredGround)) dug = ((Tileset)l.tileset).ToString();
                else if (ground == null && l.tileType == TileType.ground) ground = ((Tileset)l.tileset).ToString();
            }
            if (dug == null && ground == null && !tr.Loaded(t, out _)) return null;
            res.Add((t.x, t.y, dug ?? ground ?? "-"));
        }
        return res;
    }

    // Records AreaVerdictNote for non-range countless farm steps with remaining not-done tiles so
    // AIGoals.EndGoal(StepPath.Finished) -> AreaVerdictFor -> StepPath.AreaEnd delivers blocked n/m.
    internal static void RecordAreaVerdictForScript(World server, Entity player, AIGoal g, LifeSelection request, Snap snap, List<int2> held, List<int2> rootLeft, string text, PlantGroundCuts cuts = null)
    {
        if (g == null) return;
        var area = new List<int2>();
        var seen = new HashSet<int2>();
        void Add(int2 t) { if (seen.Add(t)) area.Add(t); }

        if (g.mode == "hoe")
        {
            foreach (var t in AreaTiles(g.where)) Add(t);
        }
        else if (snap != null)
        {
            string upper = GoalWhere(request);
            foreach (var t in snap.field)
                if (InStepRange(t, request, upper)) Add(t);
        }
        if (held != null) foreach (var t in held) Add(t);
        if (rootLeft != null) foreach (var t in rootLeft) Add(t);

        AreaVerdictNote(server, g, cuts, area, held ?? new List<int2>(), rootLeft ?? new List<int2>(), text ?? "");
    }

    // The goal's end reads the range's verdict: the step result is AreaEnd with its n/m and tiles (false: not a judged range step)
    internal static bool AreaVerdictFor(AIGoal g, ref StepEndIn x)
    {
        if (g == null || !_areaVerdicts.TryGetValue(g, out var v)) return false;
        var c = v.Count;
        x.Path = StepPath.AreaEnd; x.AreaStep = true; x.DoneN = c.DoneN; x.GroundCut = c.Ground.Count; x.HeldCut = c.Held.Count; x.RootCut = c.Root.Count;
        x.CutTiles = c.Ground; x.HeldTiles = c.Held; x.RootTiles = c.Root; x.Basis = v.Basis; x.AreaGround = v.Ground;
        if (c.NotDone > 0) x.EndWhy = null;   // a blocked end's sentence by the result (its n/m)
        return true;
    }
}
