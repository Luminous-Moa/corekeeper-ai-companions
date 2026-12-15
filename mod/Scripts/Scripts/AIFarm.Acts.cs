// AIFarm.Acts — the farm's facts for the interaction record (AIActLog): a farm tile the skill could not do (the tile failure with the
// tile's ground, dug / watered, the crop on it and a named seed's grounds), a tile it did (an ok tile of the goal run), a farm step that
// cannot be done over its range (the empty facts told once: EmptyIsFail, with the range's tiles its ground left out), an area plant
// step that ended with such tiles left, and a ground the ground fix turned.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIFarm
{
    // the empty facts recorded last for each character (RecordEmptyActNow, which then calls EmptyActWrite)
    sealed class EmptyActNote { public string Key, Code, Why; public LifeSelection Request; public Snap Snap; public float3 Me; }
    static readonly Dictionary<AIAgent, EmptyActNote> _emptyActs = new Dictionary<AIAgent, EmptyActNote>();

    static void NoteEmptyAct(LifeSelection request, Snap snap, float3 me, string code, string why, string key)
    {
        if (!AIActLog.On || AIAgent.Cur == null) return;
        _emptyActs[AIAgent.Cur] = new EmptyActNote { Key = key, Code = code, Why = why, Request = request.Copy(), Snap = snap, Me = me };
    }

    // Records and immediately writes the range failure act log once when the farm script ends blocked or with ground-cut tiles.
    internal static void RecordEmptyActNow(World w, Entity p, LifeSelection request, Snap snap, float3 me, string code, string why, string key)
    {
        if (!AIActLog.On || AIAgent.Cur == null || request == null) return;
        string actKey = string.IsNullOrEmpty(key) ? $"{request.Mode}|{request.Item}|{request.Where}|{code}" : key;
        if (code == "0" && request.Mode == "plant" && snap != null)
        {
            string upper = GoalWhere(request);
            NoteEmptyGroundMismatch(w, p, request.Item, snap.bare.FindAll(t => InWhere(t, request.Where) && InWhere(t, upper)), actKey);
        }
        NoteEmptyAct(request, snap, me, code ?? "", why ?? "", actKey);
        EmptyActWrite(w, p, actKey);
    }

    // the goal's where for the record (the step's range as the goal gave it), else the request's
    static string ActWhere(LifeSelection request) { var g = AIBrain.Goal; return g != null && g.kind == GoalKind.Farm ? g.where ?? "" : request?.Where ?? ""; }
    static string StepItemName() { var g = AIBrain.Goal; return g != null && g.kind == GoalKind.Farm && g.item != ObjectID.None ? AIActFact.ItemName(g.item.ToString()) : ""; }
    static string ItemOf(string itemKey) => itemKey == "all" || itemKey == "ground" ? "" : AIActFact.ItemName(itemKey);

    /// <summary>RecordEmptyActNow, when the farm step's empty facts of key are recorded: a range failure act when the step cannot be done, or
    /// when nothing is left to do while tiles of the step's own range (its where and the goal's bound, as its choice of tiles) were left
    /// out for their ground. Nothing to do now with no such tile is no failure.</summary>
    internal static void EmptyActWrite(World w, Entity p, string key)
    {
        if (!AIActLog.On || AIAgent.Cur == null || !_emptyActs.TryGetValue(AIAgent.Cur, out var n) || n.Key != key) return;
        _emptyActs.Remove(AIAgent.Cur);
        var request = n.Request; var snap = n.Snap;
        string act = "farm." + request.Mode, item = ItemOf(request.Item), where = ActWhere(request);
        if (AIActLog.Written(w, p, act, item, where, n.Code)) return;
        Dictionary<string, int> cut = null; List<(int x, int y, string ground)> tiles = null; int more = 0; List<string> grounds = null;
        var seed = request.Mode == "plant" ? AIFarmSeedGround.SeedOf(request.Item) : ObjectID.None;
        if (seed != ObjectID.None && snap != null)
        {
            var leftOut = AIFarmSeedGround.Cut(w, p, seed, snap.bare, out grounds);
            string upper = GoalWhere(request);
            if (!AIActFact.RangeFails(n.Code, leftOut, (x, y) => InWhere(new int2(x, y), request.Where) && InWhere(new int2(x, y), upper), out cut, out tiles, out more)) return;
            if (tiles.Count == 0) grounds = null;   // a failure of another cause than the ground: no seed's grounds either
        }
        else if (!AIActFact.EmptyIsFail(n.Code, 0)) return;
        var f = RangeFact(act, item, where, snap, n.Me, cut, tiles, more, grounds, n.Why, n.Code);
        AIActLog.WriteNow(w, p, f, true);
    }

    // AreaJudge: a count-less plant step over an area ended (Done / DoneHeld) with tiles of the area its named seed's ground left out
    static void AreaAct(World w, Entity p, AIGoal g, LifeSelection request, Snap snap, List<int2> area, string text)
    {
        if (!AIActLog.On || g == null || g.mode != "plant" || snap == null) return;
        var seed = AIFarmSeedGround.SeedOf(request.Item);
        if (seed == ObjectID.None) return;
        string act = "farm.plant", item = ItemOf(request.Item), where = g.where ?? "";
        if (AIActLog.Written(w, p, act, item, where, "area_done")) return;
        var inArea = new HashSet<int2>(area);
        var leftOut = AIFarmSeedGround.Cut(w, p, seed, snap.bare, out var grounds);
        if (!AIActFact.RangeFails("area_done", leftOut, (x, y) => inArea.Contains(new int2(x, y)), out var cut, out var tiles, out int more)) return;
        AIActLog.WriteNow(w, p, RangeFact(act, item, where, snap, snap.me, cut, tiles, more, grounds, text, "area_done"), true);
    }

    static AIActFact RangeFact(string act, string item, string where, Snap snap, float3 me, Dictionary<string, int> cut, List<(int x, int y, string ground)> tiles, int more, List<string> grounds, string why, string code)
    {
        var f = new AIActFact
        {
            Act = act, Item = item, StepItem = StepItemName(), TargetType = "area", TargetName = string.IsNullOrEmpty(where) ? "범위 정하지 않음" : AILifeWords.Where(where), Where = where,
            Rect = AIActFact.Bounds(tiles), Empty = snap?.empty.Count ?? -1, SeedsBag = snap?.seedsBag ?? -1, Cut = cut, CutTiles = tiles, CutMore = more, SeedGrounds = grounds,
            FixLeft = snap?.plan != null && grounds != null ? AIFarmGroundFixRun.FixesLeftTo(grounds) : -1, Why = why ?? "", WhyCode = code ?? "",
            HasMe = true, MeX = (int)math.round(me.x), MeY = (int)math.round(me.z),
        };
        if (tiles != null && tiles.Count > 0) { f.HasTile = true; f.X = tiles[0].x; f.Y = tiles[0].y; }
        return f;
    }
}

public partial class FarmSkill : IActFacts
{
    // the interaction record's hooks on the failures (set in the constructor; nothing while the record is off)
    void ActWire() { _fails.GroundOf = ActGround; _fails.Added = ActFail; }
    string ActGround(int x, int y) => AIActLog.On && _w != null ? AIActLog.Ground(_w, new int2(x, y)) : null;

    ObjectID ActSeed => _act != "plant" ? ObjectID.None : Seeding && _selection.SeedItems.Count > 0 ? _selection.SeedItems[0].objectID : _item;
    string ActItem => _act == "plant" ? (ActSeed == ObjectID.None ? "" : AIActFact.ItemName(ActSeed.ToString())) : StepItem;
    static string StepItem { get { var g = AIBrain.Goal; return g != null && g.kind == GoalKind.Farm && g.item != ObjectID.None ? AIActFact.ItemName(g.item.ToString()) : ""; } }
    static string StepWhere { get { var g = AIBrain.Goal; return g != null && g.kind == GoalKind.Farm ? g.where ?? "" : ""; } }
    string TileWord => _act == "hoe" ? "일굴 칸" : _act == "plant" ? "심을 칸" : _act == "water" ? "물 줄 칸" : _act == "fill" ? "물 뜰 칸" : _act == "harvest" ? "거둘 칸" : "밭 칸";

    // a tile failed (TileFailures.Added: once per tile): held for this run's end with the tile's state
    void ActFail(int x, int y, string cause, string detail, string code) => ActHold(new int2(x, y), true, cause, detail, string.IsNullOrEmpty(code) ? "no_reach" : code);

    void ActHold(int2 t, bool hasTile, string why, string detail, string code)
    {
        if (!AIActLog.On) return;
        var f = new AIActFact
        {
            Act = "farm." + _act, Item = ActItem, StepItem = StepItem, TargetType = "tile", TargetName = TileWord, Where = StepWhere,
            HasTile = hasTile, X = t.x, Y = t.y, Why = why ?? "", WhyCode = code, Detail = detail ?? "", Skill = Name,
        };
        if (_w != null) { f.HasMe = true; f.MeX = (int)math.round(_me.x); f.MeY = (int)math.round(_me.z); }
        if (hasTile && _w != null) { try { AIActLog.TileState(_w, _p, _me, t, f, ActSeed); } catch { } }
        AIActLog.Hold(_w, _p, this, f);
    }

    // IActFacts: a run that failed at its start (it never ticked: no tile tried, no summary) is one failure on its first tile; a run
    // that stopped later (a down, an error, a lost tool) is no farm failure (AIActFact.StartFailure)
    void IActFacts.ActEnded()
    {
        if (!AIActFact.StartFailure(Status == SkillStatus.Failed, _w != null, _detail != null, _fails.Count)) return;
        bool has = _tiles.Count > 0;
        ActHold(has ? _tiles[0] : default, has, Reason, "", "start");
    }

    // a tile this run did (Note, the seeder's area, a press's side change in the selection's area): an ok tile of the open run
    void ActOk(int2 t)
    {
        if (!AIActLog.On || _w == null) return;
        AIActLog.Ok(_w, _p, "farm." + _act, ActItem, StepWhere, t);
    }
}

public partial class GroundFixSkill
{
    // the ground fix closed its tile done: the ground it turned to (when it differs from the ground before) is an ok act
    void ActGround(World server, Entity player, string now) => AIActLog.GroundFixed(server, player, _t, _was, now);
}
