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
    // Record the script's range failure once, using the cuts captured when it chose the outcome.
    internal static void RecordEmptyActNow(World w, Entity p, LifeSelection request, Snap snap, float3 me, string code, string why, PlantGroundCuts cuts)
    {
        if (!AIActLog.On || AIAgent.Cur == null || request == null) return;
        string where = ActWhere(request);
        if (code == "0")
        {
            NoteGroundMismatch(cuts);
            WriteGroundActs(w, p, where, snap, me, cuts, why, code);
            return;
        }
        string act = "farm." + request.Mode, item = ItemOf(request.Item);
        if (!AIActFact.EmptyIsFail(code, 0) || AIActLog.Written(w, p, act, item, where, code)) return;
        AIActLog.WriteNow(w, p, RangeFact(act, item, where, snap, me, null, null, 0, null, why, code), true);
    }

    // the goal's where for the record (the step's range as the goal gave it), else the request's
    static string ActWhere(LifeSelection request) { var g = AIBrain.Goal; return g != null && g.kind == GoalKind.Farm ? g.where ?? "" : request?.Where ?? ""; }
    static string StepItemName() { var g = AIBrain.Goal; return g != null && g.kind == GoalKind.Farm && g.item != ObjectID.None ? AIActFact.ItemName(g.item.ToString()) : ""; }
    static string ItemOf(string itemKey) => itemKey == "all" || itemKey == "ground" ? "" : AIActFact.ItemName(itemKey);

    static void AreaAct(World w, Entity p, AIGoal g, Snap snap, PlantGroundCuts cuts, string text)
    {
        if (!AIActLog.On || g == null || g.mode != "plant" || snap == null) return;
        WriteGroundActs(w, p, g.where ?? "", snap, snap.me, cuts, text, "area_done");
    }

    static void WriteGroundActs(World w, Entity p, string where, Snap snap, float3 me, PlantGroundCuts cuts, string text, string code)
    {
        if (cuts == null) return;
        foreach (var group in cuts.Groups)
        {
            string item = ItemOf(group.seed.ToString());
            if (AIActLog.Written(w, p, "farm.plant", item, where, code)) continue;
            if (!AIActFact.RangeFails(code, group.tiles, null, out var cut, out var tiles, out int more)) continue;
            AIActLog.WriteNow(w, p, RangeFact("farm.plant", item, where, snap, me, cut, tiles, more, group.grounds, text, code), true);
        }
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
