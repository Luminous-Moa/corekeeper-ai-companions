// AIPlace — extracted from the existing implementation; behavior and state ownership are unchanged.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Inventory;
using Pug.Properties;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

// Where to put a placeable (a chest, pot or crafting station) so it does not cut a passage (먹거리 자급 마무리;
// work/2026-11/2026-11-04-먹거리-자급/4-실기.md): an AI chest and pot in a one-tile-wide cave cut the base off from
// the field (ai2 2026-11-04 F6). Looks at known, walkable, free tiles up to SearchR tiles from the AI. A footprint is
// fine when, with it blocked, the walkable tiles next to it stay in one piece with the AI (4-neighbour moves inside a
// window around it) and every own plot, known water and object next to a reachable tile keeps a reachable neighbour
// (8 neighbours, the stand rule of AIFarm.StandFor). A small dead-end pocket that does not lead out of the window may be
// closed off (cost added). Not on dug-up ground or own plots; base items (chest, pot) inside the base when the AI is
// there. The AI then stands next to it and aims there (ClientInput.wasAiming + mouseOrJoystickWorldPoint, as AIFarm):
// PlacementHandler.FindPlaceablePositionFromMouseOrJoystick takes the aimed point minus ((w-1)/2,(h-1)/2), rounded, as
// the corner tile when it is inside a box of (size + 1.5) around the player.
public static class AIPlaceSpot
{
    public const int SearchR = 5;
    public sealed class Spot { public int2 anchor, size, stand; public float score; public bool pocket; public string why = ""; }

    public static int2 SizeOf(ObjectID id)
    {
        ObjectInfo info = PugDatabase.GetObjectInfo(id, 0);
        return info != null ? new int2(math.max(1, info.prefabTileSize.x), math.max(1, info.prefabTileSize.y)) : new int2(1, 1);
    }

    internal static bool BlocksPassage(ObjectID item) =>
        PugDatabase.GetObjectInfo(item, 0) is ObjectInfo info &&
        (info.tileType.IsBlockingTile() || info.tileType.IsWallTile());

    public static float2 AimPoint(Spot s) => (float2)s.anchor + new float2((s.size.x - 1) / 2f, (s.size.y - 1) / 2f);

    // inside the placement box around the player (with a margin) and not standing on the footprint.
    // 코어-안전지대 단계 1 live run: the margins were 0.15 (box) and 0.45 (body), which left a 0.15-tile window on a
    // 1-wide corridor tile (stand next to it in the corridor) that the full-speed adjust step jumped over every time
    // (fence (12,5), door (-12,5) from the west); now 0.05 and 0.35 (~0.35-tile window).
    // 실측결함수정3 N7: one rule with the stand pick (AIPlaceGrid.PressFrom: a side of the footprint, 1.1 at most)
    public static bool InReach(Spot s, float3 me) => AIPlaceGrid.PressFrom(s.anchor.x, s.anchor.y, s.size.x, s.size.y, me.x, me.z);

    // The window around the AI as AIPlaceGrid sees it (shared by the options and the stand of a given tile). The
    // things that must stay reachable (own plots, known water, objects in the window) are named in the facts.
    private static PlaceGridInput Grid(World server, Entity player, ObjectID item, int extra, out HashSet<int2> blocked, PlaceArea area = null)
    {
        var tr = new AITileReader(server);
        float3 me = AIBody.Pos(server, player);
        int2 meT = AIEdge.StandTile(server, me);   // 재실측 결함 2
        int2 size = SizeOf(item);
        try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
        HashSet<int2> occupied;
        try { occupied = AIObjects.OccupiedInView(server, player); } catch { occupied = blocked; }
        HashSet<int2> passOccupied;
        try { passOccupied = AIObjects.PassOccupiedInView(server, player); } catch { passOccupied = blocked; }
        bool baseItem = AIBase.IsChestItem(server, item) || AICook.IsPotItem(server, item);
        int m = SearchR + math.max(size.x, size.y) + 4 + extra;
        int2 lo = meT - m;
        var ownDoors = AIEdge.WalkDoorTilesNow(server, me, meT, m);   // 실측결함수정3 N4/N6: a door seen gone is ground; 검수 Q5: my doors too
        int n = 2 * m + 1;
        var g = new PlaceGridInput
        {
            n = n, loX = lo.x, loY = lo.y, pass = new bool[n * n], noPlace = new bool[n * n], plot = new bool[n * n], dug = new bool[n * n],
            meX = meT.x, meY = meT.y, meFx = me.x, meFy = me.z, sizeX = size.x, sizeY = size.y, searchR = SearchR,
            baseItem = false, // placement has no artificial base-radius condition
             baseX = AIBase.BaseTile.x, baseY = AIBase.BaseTile.y, baseRadius = AIBase.BaseRadius,
            baseWord = AIBase.IsChestItem(server, item) ? "기지 상자: 기지" : "기지",
            water = new bool[n * n], onWater = CanGoOnWater(item), onLand = CanGoOnLand(item), noStand = new bool[n * n], door = new bool[n * n],
            footprintWalkable = PugDatabase.GetObjectInfo(item, 0) is ObjectInfo fi && fi.tileType != TileType.none && fi.tileType.IsWalkableTile(),
        };
        if (BlocksPassage(item)) g.wallAccess = AIBasePlan.WallAccess(server, player, tr, passOccupied);
        for (int x = 0; x < n; x++)
            for (int y = 0; y < n; y++)
            {
                int2 t = lo + new int2(x, y);
                int i = x * n + y;
                bool known = AIWorldFacts.IsKnown(me, t);
                g.pass[i] = known && tr.Walkable(t) && !passOccupied.Contains(t) && !AIFarm.IsWater(tr, t);
                g.noPlace[i] = AIPlaceGrid.SpawnPad(t.x, t.y) || known && IsImmune(tr, t) || occupied.Contains(t);
                g.noStand[i] = AIPlaceGrid.SpawnPad(t.x, t.y);   // recheck R1
                g.door[i] = known && ownDoors.Contains(t);    // 재실측 N-f: the walk to a stand passes own doors
                g.plot[i] = AIFarm.IsPlot(t);
                g.dug[i] = known && AIFarm.IsDug(tr, t);
                g.water[i] = known && AIFarm.IsWater(tr, t) && !IsLava(tr, t) && !blocked.Contains(t);
            }
        bool In(int2 t) => t.x >= lo.x && t.y >= lo.y && t.x < lo.x + n && t.y < lo.y + n;
        // 제작대-놓기 §2.3: a place goal's area (its centre and radius) instead of the base radius
        if (area != null) { g.baseItem = area.radius > 0f; g.baseX = area.center.x; g.baseY = area.center.y; g.baseRadius = area.radius; g.areaWord = area.word; }
        // 제작대-놓기 §2.10: the base edge plan's marks (facts on the options, never a reason to drop one)
        try { AIEdge.MarkPlaceGrid(server, player, g, item); } catch (Exception e) { AIPlayerSpikeMod.LogError("place: edge marks failed", e); g.edgeGap = null; }
        foreach (var t in AIFarm.FieldTiles(me)) if (In(t)) g.targets.Add((t.x, t.y, "밭"));
        foreach (var t in AIFarm.KnownWaterTiles) if (In(t)) g.targets.Add((t.x, t.y, "물"));
        foreach (var t in blocked)
            if (In(t)) g.targets.Add((t.x, t.y, AIObjects.ObjectAt(player, t, out ObjectID oid) && oid != ObjectID.None ? oid.ToString() : "물건"));
        return g;
    }

    // Every physically possible spot around the AI with what placing there does (AIPlaceGrid).
    public static List<PlaceOption> AllOptions(World server, Entity player, ObjectID item, HashSet<int2> extraRefused, out string note, PlaceArea area = null)
    {
        var g = Grid(server, player, item, 0, out _, area);
        foreach (var r in Refused(server, player, item)) g.refused.Add(PlaceGridInput.Key(r.x, r.y));
        if (extraRefused != null) foreach (var a in extraRefused) g.refused.Add(PlaceGridInput.Key(a.x, a.y));
        return OptionsOn(g, item, out note);
    }
    private static List<PlaceOption> OptionsOn(PlaceGridInput g, ObjectID item, out string note)
        => OptionsOn(g, item, out note, out _);
    private static List<PlaceOption> OptionsOn(PlaceGridInput g, ObjectID item, out string note, out string noteShape)
    {
        var all = AIPlaceGrid.All(g, out int looked, out int impossible);
        note = $"{item} 놓을 수 있는 자리 {all.Count}곳({SearchR}칸 안 {looked}곳 중 {impossible}곳은 놓을 수 없음: 막힘·물건·물·코어 스폰 받침·내 칸·못 감·게임이 잠시 거절)";
        noteShape = $"{item} 놓을 수 있는 자리 #곳(#칸 안 #곳 중 #곳은 놓을 수 없음: 막힘·물건·물·코어 스폰 받침·내 칸·못 감·게임이 잠시 거절)";
        if (!g.onLand)
        {
            string wn = AIPlaces.WaterOnlyNote(item.ToString(), all.Count, SearchR);
            if (wn != "") { note += "; " + wn; noteShape += "; " + AIPlaces.WaterOnlyNoteShape(item.ToString(), all.Count); }
        }
        return all;
    }

    public static Spot ToSpot(PlaceOption o) => new Spot
    {
        anchor = new int2(o.ax, o.ay), size = new int2(o.sx, o.sy), stand = new int2(o.standX, o.standY), score = o.score, pocket = o.pocket > 0, why = o.Facts,
    };

    // A spot without a decision (PlaceSkill without a tile, e.g. the test command): AIPlaceGrid.Best — a clean spot
    // when there is one; a spot with a consequence is not left out, its facts are logged.
    public static bool Choose(World server, Entity player, ObjectID item, HashSet<int2> badAnchors, out Spot spot, out string note)
        => Choose(server, player, item, badAnchors, out spot, out note, out _, out _);
    internal static bool Choose(World server, Entity player, ObjectID item, HashSet<int2> badAnchors, out Spot spot, out string note, out string noteShape, out string noteTarget)
    {
        spot = null; noteTarget = null;
        var g = Grid(server, player, item, 0, out _, null);
        if (badAnchors != null) foreach (var a in badAnchors) g.refused.Add(PlaceGridInput.Key(a.x, a.y));
        var all = OptionsOn(g, item, out string allNote, out string allNoteShape);
        var best = AIPlaceGrid.Best(all);
        if (best == null) { note = $"{item} 놓을 자리 없음: {allNote}"; noteShape = $"{item} 놓을 자리 없음: {allNoteShape}"; return false; }
        spot = ToSpot(best);
        note = $"{item} 놓을 자리 ({spot.anchor.x},{spot.anchor.y}) {spot.size.x}x{spot.size.y}: {best.Facts}; 설 칸 ({spot.stand.x},{spot.stand.y}); {allNote}";
        noteShape = note;
        return true;
    }

    // The place options for the decision model (one candidate per kind of consequence, AIPlaceGrid.Pick): each places
    // `item` on its tile from the stand it states (PlaceSkill with tile and stand, review F1) and states what placing
    // there does. `head` names the action ("상자 놓기"), `why` is the reason sentence of the caller. When no spot is
    // physically possible: no option, `none` says why (the caller puts it where the model reads its preparation,
    // review F3) and the same sentence goes to this character's blocked targets of the build (TakeNoSpot).
    // areaOnly (검수 1 F1): a place goal's options are the spots in its area only (the ones its count takes)
    public static List<AICandidate> Candidates(World server, Entity player, ObjectID item, string head, string why, bool progress, out string none, bool toBlocks = true, PlaceArea area = null, bool areaOnly = false)
        => Candidates(server, player, item, head, why, progress, out none, out _, toBlocks, area, areaOnly);
    // outside (검수 2 N1): the spots left out for lying outside the area (the caller says why there is no spot)
    // 기지 설계 B9 (design 6.1): plan — a base item (station, chest, pot) placed inside the main base goes on the base design's slot
    // (AIBasePlanPlace; null back: as before). The place goal passes false: it asks the hook itself with its target (장소별 표).
    public static List<AICandidate> Candidates(World server, Entity player, ObjectID item, string head, string why, bool progress, out string none, out int outside, bool toBlocks, PlaceArea area, bool areaOnly, PlaceHold hold = null, bool plan = true)
        => Candidates(server, player, item, head, why, progress, out none, out outside, toBlocks, area, areaOnly, hold, plan, null);

    // boundaryWord (보관base-통합 검수 사소 1): the boundary is a range, not the base's edge gaps — the 'no spot' words name it
    internal static List<AICandidate> Candidates(World server, Entity player, ObjectID item, string head, string why, bool progress, out string none, out int outside, bool toBlocks, PlaceArea area, bool areaOnly, PlaceHold hold, bool plan, HashSet<int2> boundary, string boundaryWord = null)
    {
        string planNone = null;
        var planned = plan ? AIBasePlanPlace.Options(server, player, item, head, why, progress, toBlocks, out planNone) : null;
        if (planned != null) { none = planNone; outside = 0; return planned; }
        var res = new List<AICandidate>();
        none = null;
        // 제작쪽 실기결함 1: a spot a body overlaps (the check before pressing) is refused here and the options picked again
        var g = Grid(server, player, item, 0, out _, area);
        foreach (var r in Refused(server, player, item)) g.refused.Add(PlaceGridInput.Key(r.x, r.y));
        if (boundary != null)
            for (int x = 0; x < g.n; x++)
                for (int y = 0; y < g.n; y++)
                    g.noPlace[x * g.n + y] |= !boundary.Contains(new int2(g.loX + x, g.loY + y));
        List<PlaceOption> all = null; string note = null; int outsideN = 0;
        var ov = new Dictionary<int2, bool>();
        var pick = AIPlaceGrid.GoalOptionsClear(refusedNow =>
        {
            foreach (var r in refusedNow) g.refused.Add(PlaceGridInput.Key(r.x, r.y));
            all = OptionsOn(g, item, out note);
            return AIPlaceGrid.GoalOptions(all, areaOnly && area != null, out outsideN, hold);
        }, (x, y) =>
        {
            var t = new int2(x, y);
            if (!ov.TryGetValue(t, out bool v)) ov[t] = v = OverlapAt(server, player, item, t, out _, out _);
            return v;
        }, out int overlapped);
        outside = outsideN;
        if (overlapped > 0) note += $"; 몸이 겹친 칸 {overlapped}곳 뺌";
        if (pick.Count == 0)
        {
            none = outside > 0 ? $"{head}: {AIPlaces.OutsideOnlyText(area.word, area.radius, outside)}"
                : $"{head}: 가방에 {item}이(가) 있으나 지금 둘레 {SearchR}칸 안에 놓을 수 있는 자리가 없음({note})";
            if (boundary != null && outside == 0) none = boundaryWord != null ? $"{head}: 가방에 {item}이(가) 있으나 지금 둘레 {SearchR}칸 안 {boundaryWord}에 놓을 수 있는 자리가 없음({note})" : $"{head}: 지금 손이 닿는 기지 경계 틈이 없음";
            if (toBlocks) NoteNoSpot(player, none);   // recheck R3: a caller with its own note keeps it to one sentence
            LogOnce(player, item, $"PLACE options: none for {item}: {note}");
            return res;
        }
        foreach (var o in pick)
        {
            res.Add(new AICandidate
            {
                kind = "place", key = $"place:{item}@{o.ax},{o.ay}", itemId = item, tile = new int2(o.ax, o.ay), placeAt = true, progress = progress,
                placeStand = new int2(o.standX, o.standY),
            });
        }
        LogOnce(player, item, $"PLACE options: {item} {pick.Count} of {all.Count} ({string.Join(" | ", pick.ConvertAll(o => $"({o.ax},{o.ay}) {o.EffectKey}"))}); {note}");
        return res;
    }

    public static AICandidate ExactTileCandidate(World server, Entity player, ObjectID item, int2 tile, string head, string why, bool progress, out string none, out bool noStand)
    {
        none = null;
        if (!ForTile(server, player, item, tile, false, null, null, out Spot spot, out string note, out noStand))
        {
            none = $"{head}: {(string.IsNullOrEmpty(note) ? $"({tile.x},{tile.y})에 {item}을(를) 놓을 수 없음" : note)}";
            LogOnce(player, item, $"PLACE exact: none for {item} at ({tile.x},{tile.y}): {none}");
            return null;
        }
        LogOnce(player, item, $"PLACE exact: {item} at ({spot.anchor.x},{spot.anchor.y}) stand ({spot.stand.x},{spot.stand.y})");
        return new AICandidate
        {
            kind = "place",
            key = $"place:{item}@{spot.anchor.x},{spot.anchor.y}",
            itemId = item,
            tile = spot.anchor,
            placeAt = true,
            progress = progress,
            placeStand = spot.stand,
        };
    }

    // Adds the options whose key is not in the list yet (two goals needing the same station: one set, review F8).
    public static void AddUnique(List<AICandidate> to, List<AICandidate> add)
    {
        foreach (var c in add) if (!to.Exists(x => x.key == c.key)) to.Add(c);
    }

    // "no spot" sentences of this character in this frame, for the blocked targets of the candidate build
    private static readonly Dictionary<Entity, (int frame, List<string> l)> _noSpot = new Dictionary<Entity, (int, List<string>)>();
    public static void NoteBlocked(Entity player, string s) => NoteNoSpot(player, s);   // 검수 2 N1: a caller's own sentence
    private static void NoteNoSpot(Entity player, string s)
    {
        int f = Time.frameCount;
        if (!_noSpot.TryGetValue(player, out var v) || v.frame != f) _noSpot[player] = v = (f, new List<string>());
        if (!v.l.Contains(s)) v.l.Add(s);
    }
    public static List<string> TakeNoSpot(Entity player)
    {
        if (!_noSpot.TryGetValue(player, out var v) || v.frame != Time.frameCount) return new List<string>();
        _noSpot.Remove(player);
        return v.l;
    }

    // the options are rebuilt at every candidate build: log them when they change
    private static readonly Dictionary<(Entity, ObjectID), string> _lastLog = new Dictionary<(Entity, ObjectID), string>();
    private static void LogOnce(Entity player, ObjectID item, string line)
    {
        if (_lastLog.TryGetValue((player, item), out var old) && old == line) return;
        _lastLog[(player, item)] = line;
        AIPlayerSpikeMod.Log(line);
    }

    // Spots the game refused for a while (3 presses did not place) per character and item, for RefusedSeconds: left
    // out of the options for now. Only temporary causes belong here: the spawn pad is permanent (AIPlaceGrid.SpawnPad,
    // review F2) and is never noted; a refusal while a player or creature body was on or next to the tile is not noted
    // either (it says nothing about the tile).
    public const float RefusedSeconds = 300f;
    private static readonly Dictionary<(Entity, ObjectID), Dictionary<int2, float>> _refused = new Dictionary<(Entity, ObjectID), Dictionary<int2, float>>();
    private static World _refusedWorld;
    private static void EnsureRefusedWorld(World server)
    {
        if (server == null || ReferenceEquals(_refusedWorld, server)) return;
        _refused.Clear();
        _refusedWorld = server;
    }
    public static void ClearRefused()
    {
        _refused.Clear();
        _refusedWorld = null;
    }
    private static void PruneExpiredRefused(Dictionary<int2, float> d, float now)
    {
        List<int2> expired = null;
        foreach (var kv in d)
            if (now >= kv.Value) (expired ?? (expired = new List<int2>())).Add(kv.Key);
        if (expired != null) foreach (var k in expired) d.Remove(k);
    }
    public static void NoteRefused(World server, Entity player, ObjectID item, int2 anchor, float now)
    {
        EnsureRefusedWorld(server);
        if (AIPlaceGrid.SpawnPad(anchor.x, anchor.y)) { AIPlayerSpikeMod.Log($"PLACE: ({anchor.x},{anchor.y}) refused for {item}: the spawn pad (permanent, not noted)"); return; }
        bool body = false;
        try { body = AIObjects.BodyNear(server, player, anchor); } catch { }
        if (body) { AIPlayerSpikeMod.Log($"PLACE: ({anchor.x},{anchor.y}) refused for {item} with a body on or next to it; not noted"); return; }
        if (!_refused.TryGetValue((player, item), out var d)) _refused[(player, item)] = d = new Dictionary<int2, float>();
        else PruneExpiredRefused(d, now);
        d[anchor] = now + RefusedSeconds;
        AIPlayerSpikeMod.Log($"PLACE: ({anchor.x},{anchor.y}) refused by the game for {item}; left out for {RefusedSeconds:F0}s");
        AIBasePlanPlace.Refused(item, anchor);   // 기지 설계 B9: a design slot refused a third time → bad
    }
    private static List<int2> Refused(World server, Entity player, ObjectID item)
    {
        EnsureRefusedWorld(server);
        var l = new List<int2>();
        if (!_refused.TryGetValue((player, item), out var d)) return l;
        float now = Time.realtimeSinceStartup;
        PruneExpiredRefused(d, now);
        if (d.Count == 0) { _refused.Remove((player, item)); return l; }
        foreach (var kv in d) l.Add(kv.Key);
        return l;
    }

    // why the game never takes this tile (the spawn pad, an immune tile), or null
    public static string NoPlaceText(AITileReader tr, int2 t) =>
        AIPlaceGrid.SpawnPad(t.x, t.y) ? "코어 스폰 받침(3x3)이라 게임이 놓기를 받지 않음(실측)" : IsImmune(tr, t) ? "보호 구역(immune)이라 게임이 놓기를 받지 않음" : null;
    public static string NoPlaceShape(AITileReader tr, int2 t) =>
        AIPlaceGrid.SpawnPad(t.x, t.y) ? "코어 스폰 받침(#x#)이라 게임이 놓기를 받지 않음(실측)" : IsImmune(tr, t) ? "보호 구역(immune)이라 게임이 놓기를 받지 않음" : null;

    internal static bool IsWallTileItem(ObjectID item)
    {
        ObjectInfo info = item != ObjectID.None ? PugDatabase.GetObjectInfo(item, 0) : null;
        return info != null && info.tileType.IsWallTile();
    }

    public static bool ForTile(World server, Entity player, ObjectID item, int2 anchor, bool allowImmune, HashSet<int2> badStands, int2? preferStand, out Spot spot, out string note, bool standOnly = false)
        => ForTile(server, player, item, anchor, allowImmune, badStands, preferStand, out spot, out note, out _, standOnly);

    internal static bool ForTile(World server, Entity player, ObjectID item, int2 anchor, bool allowImmune, HashSet<int2> badStands, int2? preferStand, out Spot spot, out string note, out bool noStand, bool standOnly = false, bool fillMode = false, bool groundFix = false)
        => ForTile(server, player, item, anchor, allowImmune, badStands, preferStand, out spot, out note, out _, out _, out noStand, out _, standOnly, fillMode, groundFix);

    internal static bool ForTile(World server, Entity player, ObjectID item, int2 anchor, bool allowImmune, HashSet<int2> badStands, int2? preferStand, out Spot spot, out string note, out string noteShape, out string noteTarget, out bool noStand, bool standOnly = false, bool fillMode = false, bool groundFix = false)
        => ForTile(server, player, item, anchor, allowImmune, badStands, preferStand, out spot, out note, out noteShape, out noteTarget, out noStand, out _, standOnly, fillMode, groundFix);

    internal static bool ForTile(World server, Entity player, ObjectID item, int2 anchor, bool allowImmune, HashSet<int2> badStands, int2? preferStand, out Spot spot, out string note, out string noteShape, out string noteTarget, out bool noStand, out bool targetGone, bool standOnly = false, bool fillMode = false, bool groundFix = false)
    {
        spot = null; noStand = false; targetGone = false; noteShape = null; noteTarget = null;
        var tr = new AITileReader(server);
        int2 size = SizeOf(item);
        if (fillMode && size.x == 1 && size.y == 1)
        {
            string preFw = FillFault(tr, anchor, item, out bool preAlreadyFilled, groundFix);
            if (preFw != null && preAlreadyFilled)
            {
                targetGone = true;
                note = preFw;
                noteShape = preFw;
                return false;
            }
        }
        int2 meT = AIEdge.StandTile(server, AIBody.Pos(server, player));   // 재실측 결함 2
        int far = math.max(math.abs(anchor.x - meT.x), math.abs(anchor.y - meT.y));
        var g = Grid(server, player, item, math.max(0, far - SearchR), out var blocked);
        HashSet<int2> occupiedF;
        try { occupiedF = AIObjects.OccupiedInView(server, player); } catch { occupiedF = blocked; }
        if (g.wallAccess != null && !(groundFix && fillMode && GroundFixPress(tr, anchor, item)) && g.wallAccess.Blocks(anchor.x, anchor.y, size.x, size.y))
        {
            note = $"({anchor.x},{anchor.y})는 {AIBaseWiden.KeepOpenWhy}라 비워 둠";
            noteShape = $"(#,#)는 {AIBaseWiden.KeepOpenWhy}라 비워 둠";
            noteTarget = $"({anchor.x},{anchor.y})";
            return false;
        }
        for (int fx = 0; fx < size.x; fx++)
            for (int fy = 0; fy < size.y; fy++)
            {
                int2 f = anchor + new int2(fx, fy);
                string np = NoPlaceText(tr, f);
                if (!allowImmune && np != null) { note = $"{item} 놓을 칸 ({f.x},{f.y})은 {np}"; noteShape = $"{item} 놓을 칸 (#,#)은 {NoPlaceShape(tr, f)}"; noteTarget = $"({f.x},{f.y})"; return false; }
                if (tr.HasWall(f, out _, out _, out _)) { targetGone = !fillMode && size.x == 1 && size.y == 1 && IsWallTileItem(item); note = $"{item} 놓을 칸 ({f.x},{f.y})에 이미 벽이 있음"; noteShape = $"{item} 놓을 칸 (#,#)에 이미 벽이 있음"; noteTarget = $"({f.x},{f.y})"; return false; }
                if (blocked.Contains(f) || occupiedF.Contains(f)) { note = $"{item} 놓을 칸 ({f.x},{f.y})에 이미 물건이 있음"; noteShape = $"{item} 놓을 칸 (#,#)에 이미 물건이 있음"; noteTarget = $"({f.x},{f.y})"; return false; }
                if (fillMode) { string fw = FillFault(tr, f, item, out bool alreadyFilled, groundFix); if (fw != null) { targetGone = alreadyFilled; note = fw; noteShape = fw; return false; } }
                else {
                bool water = AIFarm.IsWater(tr, f) && !IsLava(tr, f);
                if (water && !CanGoOnWater(item)) { note = $"{item}은(는) 물 위에 놓을 수 없음(게임 설정) — ({f.x},{f.y})"; noteShape = $"{item}은(는) 물 위에 놓을 수 없음(게임 설정) — (#,#)"; noteTarget = $"({f.x},{f.y})"; return false; }
                if (!water && !CanGoOnLand(item)) { note = $"{item}은(는) 물 위에만 놓임 — ({f.x},{f.y})는 물 칸이 아님"; noteShape = $"{item}은(는) 물 위에만 놓임 — (#,#)는 물 칸이 아님"; noteTarget = $"({f.x},{f.y})"; return false; }
                if (!tr.Walkable(f) && !water) { var tt = tr.Top(f).tileType; note = $"{item} 놓을 칸 ({f.x},{f.y})이 걷는 칸이 아님({tt})"; noteShape = $"{item} 놓을 칸 (#,#)이 걷는 칸이 아님({tt})"; noteTarget = $"({f.x},{f.y})"; return false; }
                }
                if (OverlapAt(server, player, item, f, out string ov, out string ovShape)) { note = $"{item} {ov}"; noteShape = $"{item} {ovShape}"; noteTarget = $"({f.x},{f.y})"; return false; }
            }
        var bad = new HashSet<long>();
        if (badStands != null) foreach (var b in badStands) bad.Add(PlaceGridInput.Key(b.x, b.y));
        long? prefer = preferStand.HasValue ? PlaceGridInput.Key(preferStand.Value.x, preferStand.Value.y) : (long?)null;
        if (!AIPlaceGrid.StandFor(g, anchor.x, anchor.y, size.x, size.y, bad, prefer, out int sX, out int sY))
        {
            if (standOnly && preferStand.HasValue && AIPlaceGrid.StandFor(g, anchor.x, anchor.y, size.x, size.y, bad, prefer, out int tx, out int ty, true) && tx == preferStand.Value.x && ty == preferStand.Value.y)
            {
                bool outsideP = AIBaseInside.Shape() != null && !AIBaseInside.InShape(preferStand.Value);
                spot = new Spot { anchor = anchor, size = size, stand = preferStand.Value, score = 0f, why = "지정한 칸" };
                note = $"{item} 지정한 칸 ({anchor.x},{anchor.y}) {size.x}x{size.y}; 설 칸 ({tx},{ty}) ({AIPlaceGrid.ThroughStandNote(outsideP)})";
                noteShape = note;
                return true;
            }
            noStand = true;
            bool hasDiag = AIPlaceGrid.DiagonalStand(g, anchor.x, anchor.y, size.x, size.y, bad, out int dx, out int dy);
            string diag = hasDiag ? "; " + AIPlaceGrid.DiagonalLeftOutNote(dx, dy) : "";
            string diagShape = hasDiag ? "; " + AIPlaceGrid.DiagonalLeftOutShape : "";
            note = $"{item} 놓을 칸 ({anchor.x},{anchor.y}) 옆(4방향)에 놓을 칸을 지나지 않고 갈 수 있는 설 칸이 없음{(bad.Count > 0 ? $"(못 간 설 칸 {bad.Count}개 뺌)" : "")}{diag}";
            noteShape = $"{item} 놓을 칸 (#,#) 옆(#방향)에 놓을 칸을 지나지 않고 갈 수 있는 설 칸이 없음{(bad.Count > 0 ? "(못 간 설 칸 #개 뺌)" : "")}{diagShape}";
            noteTarget = $"({anchor.x},{anchor.y})";
            return false;
        }
        int2 stand = new int2(sX, sY);
        bool asOption = preferStand.HasValue && math.all(preferStand.Value == stand);
        if (standOnly && !asOption)
        {
            bool outsideStand = AIBaseInside.Shape() != null && !AIBaseInside.InShape(preferStand.Value);
            string sideW = outsideStand ? "바깥" : "안쪽";
            if (AIPlaceGrid.StandFor(g, anchor.x, anchor.y, size.x, size.y, bad, prefer, out int cx, out int cy, true) && cx == preferStand.Value.x && cy == preferStand.Value.y)
            {
                spot = new Spot { anchor = anchor, size = size, stand = preferStand.Value, score = 0f, why = "지정한 칸" };
                note = $"{item} 지정한 칸 ({anchor.x},{anchor.y}) {size.x}x{size.y}; 설 칸 ({cx},{cy}) ({AIPlaceGrid.ThroughStandNote(outsideStand)})";
                noteShape = note;
                return true;
            }
            note = $"{item} 놓을 칸 ({anchor.x},{anchor.y})은 {sideW} ({preferStand.Value.x},{preferStand.Value.y})에서만 놓는데 그 칸으로 갈 수 없음";
            noteShape = $"{item} 놓을 칸 (#,#)은 {sideW} (#,#)에서만 놓는데 그 칸으로 갈 수 없음";
            noteTarget = $"({anchor.x},{anchor.y})";
            spot = null; return false;
        }
        spot = new Spot { anchor = anchor, size = size, stand = stand, score = 0f, why = "지정한 칸" };
        note = $"{item} 지정한 칸 ({anchor.x},{anchor.y}) {size.x}x{size.y}; 설 칸 ({stand.x},{stand.y}){(preferStand.HasValue ? (asOption ? " (후보의 설 칸)" : $" (후보의 설 칸 ({preferStand.Value.x},{preferStand.Value.y})은 지금 못 감)") : " (길로 가장 가까운 칸)")}";
        noteShape = note;
        return true;
    }

    private static bool AllowsBlockingObjects(ObjectID item)
    {
        if (item == ObjectID.None) return false;
        try
        {
            var pr = PugDatabase.GetComponent<ObjectPropertiesCD>(item, 0);
            return pr.IsValid && pr.Has(119039444);
        }
        catch { return false; }
    }

    public static bool OverlapAt(World server, Entity player, ObjectID item, int2 t, out string note, out string noteShape)
    {
        note = ""; noteShape = "";
        try
        {
            var em = server.EntityManager;
            bool itemAllows = AllowsBlockingObjects(item);
            ObjectInfo itemInfo = item != ObjectID.None ? PugDatabase.GetObjectInfo(item, 0) : null;
            TileType itemTileType = itemInfo != null ? itemInfo.tileType : TileType.none;
            Entity itemPrefab = item != ObjectID.None && server != null && server.IsCreated ? AIGameData.PrimaryPrefab(em, item, 0) : Entity.Null;
            bool placingElectronic = itemPrefab != Entity.Null && em.HasComponent<Pug.Automation.ElectricityCD>(itemPrefab) && itemTileType != TileType.circuitPlate;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<Unity.Physics.PhysicsCollider>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
                foreach (var e in ents)
                {
                    if (e == player || em.HasComponent<PlayerGhost>(e) || em.HasComponent<EnemyCD>(e) || em.HasComponent<CattleCD>(e) || em.HasComponent<TileCD>(e) || em.HasComponent<CritterCD>(e)
                        || em.HasComponent<PetCD>(e) || em.HasComponent<MinionCD>(e) || em.HasComponent<PickUpItemCD>(e)) continue;
                    var lt = em.GetComponentData<LocalTransform>(e);
                    if (math.distance(lt.Position.xz, (float2)t) > 3f) continue;
                    var pc = em.GetComponentData<Unity.Physics.PhysicsCollider>(e);
                    if (!pc.IsValid) continue;
                    var box = pc.Value.Value.CalculateAabb(new Unity.Mathematics.RigidTransform(lt.Rotation, lt.Position));
                    if (!AIPlaceGrid.OverlapsPlaceBox(t.x, t.y, box.Min.x, box.Min.z, box.Max.x, box.Max.z)) continue;
                    ObjectID hitId = em.GetComponentData<ObjectDataCD>(e).objectID;
                    bool hitAllows = em.HasComponent<ObjectPropertiesCD>(e) && em.GetComponentData<ObjectPropertiesCD>(e).IsValid && em.GetComponentData<ObjectPropertiesCD>(e).Has(119039444);
                    bool hitIsFirefly = em.HasComponent<FireflyCD>(e);
                    bool hitUnclearable = (em.HasComponent<IndestructibleCD>(e) && em.IsComponentEnabled<IndestructibleCD>(e))
                        || em.HasComponent<WayPointCD>(e) || em.HasComponent<PortalCD>(e)
                        || em.HasComponent<EventTerminalCD>(e);
                    bool hitRequiresDrill = em.HasComponent<RequiresDrillCD>(e);
                    bool hitHasElectricity = em.HasComponent<Pug.Automation.ElectricityCD>(e);
                    bool hitHasPseudo = em.HasComponent<PseudoTileCD>(e);
                    TileType hitPseudoType = hitHasPseudo ? em.GetComponentData<PseudoTileCD>(e).tileType : TileType.none;
                    bool hitIsCircuitPlate = hitHasPseudo && hitPseudoType == TileType.circuitPlate;
                    bool hitIsAncientCircuitPlate = hitHasPseudo && hitPseudoType == TileType.ancientCircuitPlate;
                    bool samePseudoTileType = itemTileType != TileType.none && hitHasPseudo && hitPseudoType == itemTileType;
                    if (!AIPlaceGrid.OverlapBlocksPlacement(itemAllows, hitAllows, item != ObjectID.None && hitId == item, hitIsFirefly, hitUnclearable, hitRequiresDrill,
                        placingElectronic, hitHasElectricity, hitIsCircuitPlate, hitIsAncientCircuitPlate, samePseudoTileType)) continue;
                    bool clearable = !hitUnclearable && !hitRequiresDrill;
                    string what = hitId.ToString();
                    note = AIPlaceGrid.OverlapNote(what, lt.Position.x, lt.Position.z, t.x, t.y, clearable);
                    noteShape = AIPlaceGrid.OverlapNoteShape(what, clearable);
                    return true;
                }
            using (var pq = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var ps = pq.ToEntityArray(Allocator.Temp))
                foreach (var e in ps)
                {
                    if (e == player) continue;
                    var p = em.GetComponentData<LocalTransform>(e).Position;
                    if (!AIPlaceGrid.OverlapsPlaceBox(t.x, t.y, p.x - StillBodies.BodyHalf, p.z - StillBodies.BodyHalf, p.x + StillBodies.BodyHalf, p.z + StillBodies.BodyHalf)) continue;
                    float still = _stillBodies.Still(((long)e.Index << 32) | (uint)e.Version, p.x, p.z, Time.realtimeSinceStartup);
                    if (still < StillBodies.StillSeconds) continue;
                    note = StillBodies.Note(p.x, p.z, t.x, t.y, still);
                    noteShape = StillBodies.NoteShape;
                    return true;
                }
            using (var cq = em.CreateEntityQuery(ComponentType.ReadOnly<CattleCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var cs = cq.ToEntityArray(Allocator.Temp))
                foreach (var e in cs)
                {
                    if (e == player || AIObjects.IsDestroyed(em, e)) continue;
                    var lt = em.GetComponentData<LocalTransform>(e);
                    if (math.distance(lt.Position.xz, (float2)t) > 3f) continue;
                    bool overlaps;
                    if (em.HasComponent<Unity.Physics.PhysicsCollider>(e))
                    {
                        var pc = em.GetComponentData<Unity.Physics.PhysicsCollider>(e);
                        if (pc.IsValid)
                        {
                            var box = pc.Value.Value.CalculateAabb(new Unity.Mathematics.RigidTransform(lt.Rotation, lt.Position));
                            overlaps = AIPlaceGrid.OverlapsPlaceBox(t.x, t.y, box.Min.x, box.Min.z, box.Max.x, box.Max.z);
                        }
                        else overlaps = AIPlaceGrid.OverlapsPlaceBox(t.x, t.y, lt.Position.x - StillBodies.BodyHalf, lt.Position.z - StillBodies.BodyHalf, lt.Position.x + StillBodies.BodyHalf, lt.Position.z + StillBodies.BodyHalf);
                    }
                    else
                    {
                        overlaps = AIPlaceGrid.OverlapsPlaceBox(t.x, t.y, lt.Position.x - StillBodies.BodyHalf, lt.Position.z - StillBodies.BodyHalf, lt.Position.x + StillBodies.BodyHalf, lt.Position.z + StillBodies.BodyHalf);
                    }
                    if (!overlaps) continue;
                    string what = em.HasComponent<ObjectDataCD>(e) && em.GetComponentData<ObjectDataCD>(e).objectID != ObjectID.None
                        ? em.GetComponentData<ObjectDataCD>(e).objectID.ToString() : "가축";
                    note = AIPlaceGrid.CattleOverlapNote(what, lt.Position.x, lt.Position.z, t.x, t.y);
                    noteShape = AIPlaceGrid.CattleOverlapNoteShape(what);
                    return true;
                }
        }
        catch (Exception ex) { AIPlayerSpikeMod.Log($"PLACE: overlap check at ({t.x},{t.y}) failed ({ex.GetType().Name}); not counted"); }
        return false;
    }
    private static readonly StillBodies _stillBodies = new StillBodies();   // K1 실기 결함 4: how long each person has stood where it stands (bodies are world things, not one member's)

    // Can this item go on a water tile? The game decides per item: PlacementHandler.Activate sets canPlaceOnWater from
    // the placement prefab's ObjectPropertiesCD (a placement-settings flag -975748197, then -1324171664), and
    // ShouldCheckPlaceObjectOnTile accepts a water tile (not lava, tileset 3) only then. Same lookup as AIFarm's stage times.
    private static readonly Dictionary<ObjectID, bool> _onWater = new Dictionary<ObjectID, bool>();
    public static bool CanGoOnWater(ObjectID item)
    {
        if (_onWater.TryGetValue(item, out bool v)) return v;
        v = false;
        try
        {
            var pr = PugDatabase.GetComponent<ObjectPropertiesCD>(item, 0);
            v = pr.IsValid && pr.Has(-975748197) && pr.Has(-1324171664);
            if (!v && pr.IsValid && pr.TryGetList(-789473209, out NativeArray<ObjectID> allowObjs, (AllocatorManager.AllocatorHandle)Allocator.Temp))
            {
                try { foreach (var id in allowObjs) if (id == ObjectID.Water || (PugDatabase.HasComponent<TileCD>(id) && PugDatabase.GetComponent<TileCD>(id).tileType == TileType.water && PugDatabase.GetComponent<TileCD>(id).tileset != 3)) { v = true; break; } }
                finally { if (allowObjs.IsCreated) allowObjs.Dispose(); }
            }
            if (!v && PugDatabase.GetObjectInfo(item, 0) is ObjectInfo bi && AIPlaceGoal.TileGoesOnWater(bi.tileType)) v = true;
        }
        catch (Exception e) { AIPlayerSpikeMod.Log($"PLACE: water rule of {item} unreadable ({e.GetType().Name}); not on water"); }
        _onWater[item] = v;
        AIPlayerSpikeMod.Log($"PLACE: {item} {(v ? "can" : "cannot")} go on water (game placement flag)");
        return v;
    }

    // 실게임3 R-b: may this item go on a ground (walkable) tile? The game's canPlaceOnWalkableTiles (PlacementHandler.
    // Activate: the placement-settings flag -975748197, then 1497889171; true without settings), and a bridge tile is
    // water only (AIPlaces.LandOk). One rule for the place options, a given tile and rect / line.
    private static readonly Dictionary<ObjectID, bool> _onLand = new Dictionary<ObjectID, bool>();
    public static bool CanGoOnLand(ObjectID item)
    {
        if (_onLand.TryGetValue(item, out bool v)) return v;
        v = true;
        bool settings = false, land = false; string tt = "none";
        try
        {
            var pr = PugDatabase.GetComponent<ObjectPropertiesCD>(item, 0);
            settings = pr.IsValid && pr.Has(-975748197);
            land = settings && pr.Has(1497889171);
            if (PugDatabase.GetObjectInfo(item, 0) is ObjectInfo li) tt = li.tileType.ToString();
            v = AIPlaces.LandOk(settings, land, tt);
        }
        catch (Exception e) { AIPlayerSpikeMod.Log($"PLACE: ground rule of {item} unreadable ({e.GetType().Name}); ground allowed"); }
        _onLand[item] = v;
        AIPlayerSpikeMod.Log($"PLACE: {item} {(v ? "can" : "cannot")} go on ground (settings {settings}, land flag {land}, tile {tt})");
        return v;
    }

    public static bool IsLava(AITileReader tr, int2 t) { var top = tr.Top(t); return top.tileType == TileType.water && top.tileset == 3; }

    // crossfill X3 (2026-11-24 물건너기 설계 3-4b, M2·M10): a fill tile's reads — a ground or bridge layer under (a wall block pressed there
    // stands as a wall: decomp PlaceObjectSlot.GetTileTypeToPlace), the kind of a tile that is not walkable and holds no wall or big root
    public static bool GroundOrBridge(List<TileCD> layers) { foreach (var l in layers) if (l.tileType == TileType.ground || l.tileType == TileType.bridge) return true; return false; }
    public static FillKind FillKindOf(AITileReader.Cell c) => c.HasWall || c.HasRoot || c.Walkable ? FillKind.None : AIFillCross.KindOf(c.Top.tileType == TileType.water, c.Top.tileset, c.Top.tileType == TileType.pit);
    /// <summary>Why `item` cannot fill tile f (null: it can) — the tile now (AIFillCross.Before) and the item's game flags for its kind (a
    /// bridge on water only; a wall block that makes ground; groundFix — the ground fix's fill: a ground tile item takes too
    /// (AIFillCrossGame.GroundFillOf), with the same pit / water flags).</summary>
    public static string FillFault(AITileReader tr, int2 f, ObjectID item, bool groundFix = false)
        => FillFault(tr, f, item, out _, groundFix);

    internal static string FillFault(AITileReader tr, int2 f, ObjectID item, out bool alreadyFilled, bool groundFix = false)
    {
        alreadyFilled = false;
        var layers = new List<TileCD>(8); tr.Read(f, out var c, layers);
        var k = FillKindOf(c);
        var pv = AIFillCross.Before(c.Walkable, c.HasWall, GroundOrBridge(layers), k != FillKind.None);
        if (pv != AIFillCross.Press.Press)
        {
            alreadyFilled = pv == AIFillCross.Press.AlreadyFilled;
            return $"{item} 메울 칸 ({f.x},{f.y}): {AIFillCross.PressWords(pv)}";
        }
        bool bridge = AIFillCrossGame.IsBridge(item);
        bool makes = groundFix ? AIFillCrossGame.GroundFillOf(item, out _) : AIFillCrossGame.MakesGround(item);
        bool ok = bridge ? k == FillKind.Water : makes && (k == FillKind.Water ? CanGoOnWater(item) : k == FillKind.Pit ? AIFillCrossGame.CanGoOnPit(item) : AIFillCrossGame.CanGoOnLava(item));
        return ok ? null : $"{item}은(는) {AIFillCross.Word(k)} 칸을 메울 수 없음(게임 설정) — ({f.x},{f.y})";
    }
    /// <summary>The ground fix's fill of tile f with `item` would be a press that makes ground: a pit or water with no ground or bridge
    /// under and the item takes it (FillFault with groundFix). Only then the base's keep-open check (wallAccess) is not asked: the block
    /// turns to ground there, no wall stands.</summary>
    public static bool GroundFixPress(AITileReader tr, int2 f, ObjectID item) => !AIFillCrossGame.IsBridge(item) && FillFault(tr, f, item, true) == null;

    // 칸 읽기 빠른 길 2: an immune layer anywhere in the cell's layers, from one pass without a List
    public static bool IsImmune(AITileReader tr, int2 t) { tr.Read(t, out var c); return c.HasImmune; }

    // 코어-안전지대 단계 1: is `item` placed on the footprint (anchor, size)? A tile item (ObjectInfo.tileType set: wall
    // blocks, wood wall, fence, floor, rug, bridge) by a layer of that type on a footprint tile that was not there before
    // placing (`layersBefore`, LayersOn at the pick; review F5); an object (door, fence gate, torch, ...) by an entity of
    // that id on the footprint that was not in `before` (review F4: the game puts it on the aimed tiles,
    // PlacementHandler.cs:220-223, so no tile around them counts).
    // Returns true when item places onto the tilemap (has TileCD on its server prefab) rather than spawning a placed entity.
    public static bool IsTilemapItem(World server, ObjectID item)
    {
        ObjectInfo info = PugDatabase.GetObjectInfo(item, 0);
        if (info == null || info.tileType == TileType.none) return false;
        Entity prefab = server != null && server.IsCreated ? AIGameData.PrimaryPrefab(server.EntityManager, item, 0) : Entity.Null;
        bool hasPrefab = prefab != Entity.Null;
        bool hasTileCd = hasPrefab && server.EntityManager.HasComponent<TileCD>(prefab);
        return AIPlaces.IsTilemapPlaced(true, hasPrefab, hasTileCd, info.tileType.IsPseudoTile());
    }

    public static bool PlacedAt(World server, ObjectID item, int2 anchor, int2 size, HashSet<Entity> before, HashSet<(int2, TileType, int)> layersBefore, out string what)
    {
        what = "";
        ObjectInfo info = PugDatabase.GetObjectInfo(item, 0);
        if (info != null && IsTilemapItem(server, item))
        {
            var tr = new AITileReader(server);
            var layers = new List<TileCD>(8);   // 칸 읽기 빠른 길 3: one list for the footprint, filled per tile as Layers gave it
            for (int fx = 0; fx < size.x; fx++)
                for (int fy = 0; fy < size.y; fy++)
                {
                    int2 f = anchor + new int2(fx, fy);
                    layers.Clear();
                    tr.Read(f, out _, layers);
                    foreach (var l in layers)
                        if (l.tileType == info.tileType && (layersBefore == null || !layersBefore.Contains((f, l.tileType, l.tileset))))
                        {
                            what = $"타일 {l.tileType} tileset={l.tileset}{(l.tileset != info.tileset ? $"(아이템 tileset {info.tileset}와 다름)" : "")} ({f.x},{f.y})";
                            return true;
                        }
                }
            return false;
        }
        var e = EntityOn(server, item, anchor, size, before);
        if (e == Entity.Null) return false;
        var em = server.EntityManager;
        float3 p = em.GetComponentData<LocalTransform>(e).Position;
        what = $"물체 {item} ({p.x:F1},{p.z:F1}) variation={em.GetComponentData<ObjectDataCD>(e).variation}";
        return true;
    }

    // the tile layers on the footprint now (taken when the spot is picked, compared at the end)
    public static HashSet<(int2, TileType, int)> LayersOn(World server, int2 anchor, int2 size)
    {
        var res = new HashSet<(int2, TileType, int)>();
        var tr = new AITileReader(server);
        var layers = new List<TileCD>(8);   // 칸 읽기 빠른 길 3: as in PlacedAt
        for (int fx = 0; fx < size.x; fx++)
            for (int fy = 0; fy < size.y; fy++)
            {
                int2 f = anchor + new int2(fx, fy);
                layers.Clear();
                tr.Read(f, out _, layers);
                foreach (var l in layers) res.Add((f, l.tileType, l.tileset));
            }
        return res;
    }

    // an entity of `item` whose tile is on the footprint, not in `skip`
    public static Entity EntityOn(World server, ObjectID item, int2 anchor, int2 size, HashSet<Entity> skip)
    {
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (em.GetComponentData<ObjectDataCD>(e).objectID != item || (skip != null && skip.Contains(e))) continue;
                if (em.HasComponent<ContainedObjectsBuffer>(e) && em.HasComponent<PlayerGhost>(e)) continue;
                if (em.HasComponent<PickUpItemCD>(e)) continue;
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                if (t.x >= anchor.x && t.y >= anchor.y && t.x < anchor.x + size.x && t.y < anchor.y + size.y) return e;
            }
        return Entity.Null;
    }

    public static HashSet<Entity> EntitiesNear(World server, ObjectID item, int2 anchor, int2 size)
    {
        var res = new HashSet<Entity>();
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (em.GetComponentData<ObjectDataCD>(e).objectID != item) continue;
                if (em.HasComponent<ContainedObjectsBuffer>(e) && em.HasComponent<PlayerGhost>(e)) continue;
                if (em.HasComponent<PickUpItemCD>(e)) continue;
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                if (t.x >= anchor.x - 2 && t.y >= anchor.y - 2 && t.x <= anchor.x + size.x + 1 && t.y <= anchor.y + size.y + 1) res.Add(e);
            }
        return res;
    }

}

// Places a crafting station / chest / pot from the bag the way a client does with a placeable item in hand: hold it in
// the hotbar slot, aim at a tile and hold the secondary use (PlaceObjectSlot.UpdateEquipment: secondInteractHeld ->
// PlaceItem at PlacementCD.bestPositionToPlaceAt; the server checks that the spot is free). The tile is the
// option the decision model chose (AIPlaceSpot.Candidates: each spot states what placing there cuts; 코어-안전지대 단계 1)
// or, without a tile, AIPlaceSpot.Choose; the AI walks next to it first. A given tile that does not take after 3 presses
// fails and is left out of the options for a while (a chosen spot: the next one, 3 spots). Done when the bag has one
// less — or, for a facility, the game took the placing and a new one stands on the spot (AIPlaces.WentDown) — and the
// chest / pot / station is in view within 3 tiles, or the tile layer / new object is on the footprint
// (wall blocks, wood wall, fence, floor, door, fence gate, torch: AIPlaceSpot.PlacedAt).
public class PlaceSkill : AISkill
{
    sealed class WallPress
    {
        public PlaceSkill Owner;
        public float Until;
    }

    static readonly ConditionalWeakTable<World, WallPress> WallPresses = new ConditionalWeakTable<World, WallPress>();
    private readonly ObjectID _item;
    public bool TileFault { get; private set; }   // 제작대-놓기 재검수 N2: Start failed because of the tile (no spot / stand), not the bag or the hand slot
    public bool PressRefused { get; private set; }
    public bool BodyBlocked { get; private set; }
    private int _slot, _before, _presses, _spots;
    private AIBoat.PendingLaunch _launch;
    private float _pressAt = -1f, _lastLog;
    private bool _blocksPassage, _pressSent, _facility;
    private uint _tookThen;          // PlacingTick at the first press on the spot
    private World _wallPressWorld;
    private bool _settleOn;          // 합치기 전 수정 1: at the stand, standing still for the press (AIPlaceGrid.PressStep)
    private PlacePressState _press;
    private readonly HashSet<Entity> _chestsBefore = new HashSet<Entity>();   // chests in view before placing (a chest: the new one becomes this character's)
    private readonly HashSet<int2> _badAnchors = new HashSet<int2>();
    private AIPlaceSpot.Spot _spot;
    private readonly AIWalkStep _walk = new AIWalkStep();
    public override bool HoldsDoor => _walk.HoldsDoor;
    // 코어-안전지대 단계 1: a given tile (AIPlaceSpot.ForTile) instead of a chosen spot; a failed stand is dropped and the
    // next one is tried (3 stands); the tile itself is not changed.
    private readonly int2? _target;
    private readonly bool _allowImmune;
    private readonly HashSet<int2> _badStands = new HashSet<int2>();
    private HashSet<Entity> _sameBefore = new HashSet<Entity>();   // entities of this item around the spot before placing (an object: the new one is not among them)
    private HashSet<(int2, TileType, int)> _layersBefore;            // the footprint's tile layers before placing (a tile item: a new layer of its type)
    private readonly int2? _stand;                                   // the stand the chosen option stated (review F1)
    public PlaceSkill(ObjectID item) { Name = "놓기"; _item = item; SetWorkKey($"place:{item}", FailureWorkKeyFact.Plain($"place:{item}")); }
    public ObjectID Item => _item;
    public int Presses => _presses;   // 기지 넓히기 1차 X3: read only — the seal counts a tile the game does not take after 4 presses as a failure (the skill itself keeps pressing)
    public bool PlanSlot;
    public bool DebtFill;
    private float _debtSettleStart = -1f;
    // crossfill X3 (2026-11-24 물건너기 설계 3-4b, M2·M4·M10): a fill of the route (TunnelSkill's fill child) — ForTile takes the water / pit / lava
    // tile (fillMode), the tile is read right before each press (filled already: done with no press; water over ground: failed), done when the
    // tile is walkable with no wall layer (a filled tile takes ground, not the item's wall layer), and nothing is noted as a placed wall / edge
    // wall / goal or design slot placing
    public bool FillMode;
    // the ground fix's fill (with FillMode): a ground tile item takes too; on a pit or water that the press turns to ground the base's
    // keep-open check is not asked (the farm zone's tiles); water on top (not lava) right before a press — no press, ended (WaterStop)
    public bool GroundFix;
    public bool WaterStop { get; private set; }
    private float _lessAt = -1f;   // 검수 I3 (가): when the bag first showed the fill block gone
    public bool FillCellFault { get; private set; }   // 재검수 R2: the fill failed by the tile (a wall stood, no ground after the block) — the member's 10-min book
    public bool Judged;               // 기지 넓히기 1차 X5 (plan-6 HEAD 덧붙임 ④): the widen store decided on the chest itself — the store / place goal chest lines are not asked again
    private readonly bool _standOnly;   // 단계 2: only the given stand (the tile that closes a gap is placed from inside)
    public PlaceSkill(ObjectID item, int2 tile, bool allowImmune = false, int2? stand = null, bool standOnly = false)
    {
        Name = "놓기"; _item = item; _target = tile; _allowImmune = allowImmune; _stand = stand; _standOnly = standOnly && stand.HasValue;
        SetWorkKey($"place:{item}@{tile.x},{tile.y}", FailureWorkKeyFact.AtTile($"place:{item}@#,#", tile.x, tile.y));
    }

    public override bool Start(World server, Entity player, float now)
    {
        var inv = AIBody.InventoryCounts(server, player);
        inv.TryGetValue(_item, out _before);
        if (_before <= 0) { Status = SkillStatus.Failed; Reason = $"가방에 {_item}이(가) 없음"; return false; }
        _slot = AICraft.HotbarSlotFor(server, player, _item, out string swap);
        if (!string.IsNullOrEmpty(swap)) { Facts.Add(swap); AIPlayerSpikeMod.Log($"SKILL 놓기: {swap}"); }
        if (_slot < 0) { Status = SkillStatus.Failed; Reason = "손 칸으로 옮길 자리가 없음"; return false; }
        if (!Pick(server, player, out string why, out string whyShape, out string whyTarget, out bool targetGone))
        {
            Status = SkillStatus.Failed;
            if (targetGone) End = SkillEnd.TargetGone;
            SetFailure(FailureReasonFact.Fixed(why, whyShape ?? why, whyTarget));
            if (why != null && (why.Contains("멈춰 선 사람") || why.Contains("가축 "))) BodyBlocked = true;
            else TileFault = true;
            return false;
        }
        // 상자분류정리 K3 3-7 2: the store goal's chest-path place line was taken — asked again now; allowed: the base's placing mark begins here
        // (offering the line only checks), skipped meanwhile: not placed
        if (!Judged && AITestSwitches.ChestSortActive && AIBrain.Goal.kind == GoalKind.Store && !AIShare.ChestPrepPlaceTaken(server, player, _item, out string chestWhy)) { Status = SkillStatus.Failed; Reason = chestWhy; return false; }
        // 상자분류정리 K3 (review-k34b N1): a place goal's chest skill starts — its held go renews the base's '놓는 중' once more (the skill may run past 60 s
        // with no recheck); another member holds it now → the skill fails with why (the goal's next check ends it as skipped)
        if (!Judged && AITestSwitches.ChestSortActive && AIBrain.Goal.kind == GoalKind.Place && AIBase.IsChestItem(server, _item) && !AIPlaceGoal.ChestSkillStart(out string renewWhy)) { Status = SkillStatus.Failed; Reason = renewWhy; return false; }
        if (AIBase.IsChestItem(server, _item)) foreach (var c in AIBase.ChestsInView(server, player)) _chestsBefore.Add(c.entity);
        if (AICook.IsPotItem(server, _item)) foreach (var p in AICook.PotsInView(server, player)) _chestsBefore.Add(p.entity);   // pots in view before: the new one is remembered at once (AICook)
        foreach (var s in AICraft.StationsInView(server, player)) if (s.id == _item) _chestsBefore.Add(s.entity);   // 실게임3 R-a: stations of this kind before
        if (AIPlaceGoal.IsPowerSourceFacility(server, _item))
            foreach (var s in AIPlaceGoal.PowerFacilitiesInView(server, player)) if (s.id == _item) _chestsBefore.Add(s.entity);
        _facility = !FillMode && AIBasePlanPlace.SlotOccupantItem(server, _item);
        Facts.Add($"item={_item} slot={_slot}");
        return true;
    }

    private bool Pick(World server, Entity player, out string note, out string noteShape, out string noteTarget, out bool targetGone)
    {
        ReleaseWallPress();
        _blocksPassage = AIPlaceSpot.BlocksPassage(_item);
        _spots++;
        targetGone = false;
        bool ok = _target.HasValue
            ? AIPlaceSpot.ForTile(server, player, _item, _target.Value, _allowImmune, _badStands, _stand, out _spot, out note, out noteShape, out noteTarget, out _, out targetGone, _standOnly, FillMode, GroundFix)
            : AIPlaceSpot.Choose(server, player, _item, _badAnchors, out _spot, out note, out noteShape, out noteTarget);
        AIPlayerSpikeMod.Log($"SKILL 놓기: {note}");
        Facts.Add(note);
        _presses = 0; _pressAt = -1f; _pressSent = false; _settleOn = false; _press = null; _debtSettleStart = -1f;
        if (ok) { _sameBefore = AIPlaceSpot.EntitiesNear(server, _item, _spot.anchor, _spot.size); _layersBefore = AIPlaceSpot.LayersOn(server, _spot.anchor, _spot.size); }
        return ok;
    }

    private WalkFailWords _lastWalk;
    private SkillEnd _lastEnd;

    private BodyInput Retry(World server, Entity player, string why, WalkFailWords walk = null, SkillEnd end = SkillEnd.None)
    {
        _lastWalk = walk;
        _lastEnd = end;
        AIPlayerSpikeMod.Log($"SKILL 놓기: {(_target.HasValue ? $"stand ({_spot.stand.x},{_spot.stand.y}) for" : "spot")} ({_spot.anchor.x},{_spot.anchor.y}) dropped: {why}");
        if (_target.HasValue) _badStands.Add(_spot.stand); else _badAnchors.Add(_spot.anchor);
        _walk.Stop();
        if (_spots >= 3) ObserveOnce("place-spots", _target.HasValue ? $"({_spot.anchor.x},{_spot.anchor.y})에 설 칸 3곳에서 놓지 못함(마지막: {why})" : $"놓을 자리 3곳에 놓지 못함(마지막: {why})");
        if (!Pick(server, player, out string note, out string noteShape, out string noteTarget, out bool targetGone))
        {
            if (targetGone)
            {
                TileFault = true;
                return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(note, noteShape ?? note, noteTarget), SkillEnd.TargetGone);
            }
            if (_lastWalk != null)
            {
                string finalReason = NoteWalk(WalkFailWords.Of(note + " · ", _lastWalk.Reason, _lastWalk.Key, _lastWalk.Head, "", _lastWalk.NavFail, _lastWalk.NoWay,
                    (noteShape ?? note) + " · ", _lastWalk.KeyShape, _lastWalk.KeyShape, "", noteTarget ?? _lastWalk.ReasonTarget));
                return Finish(SkillStatus.Failed, finalReason, _lastEnd);
            }
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(note, noteShape ?? note, noteTarget));
        }
        return BodyInput.Idle;
    }

    private bool TryResolveLoadedWall(World server, out BodyInput result)
    {
        result = default;
        if (!_target.HasValue) return false;
        if (!AIWallData.TryReadLoadedWall(server, _target.Value, out bool loaded, out bool hasWall, out ObjectID actualWall) || !loaded || !hasWall)
            return false;
        if (actualWall == _item && _item != ObjectID.None && _presses > 0)
        {
            try { AIEdge.NotePlaced(server, _item, _target.Value); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge: note placed failed", e); }
            AIPlacedWallBook.Note(server, _item, _target.Value);
        }
        else if (actualWall != ObjectID.None && (actualWall != _item || _presses == 0))
            AIPlacedWallBook.NoteFallback(server, actualWall, _target.Value);
        result = Placed(server, $"{_item} 놓음({_target.Value.x},{_target.Value.y})");
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (_wallPressWorld != null && now - _pressAt >= 0.8f) ReleaseWallPress();
        var inv = AIBody.InventoryCounts(server, player);
        inv.TryGetValue(_item, out int have);
        if (DebtFill && _target.HasValue)
        {
            bool pressingNow = _pressAt >= 0f && now - _pressAt <= 0.8f;
            string cut = DigFillRules.FillWatchCut(_presses, pressingNow, DigFillRules.FillElapsed(_debtSettleStart, now));
            if (cut != null)
            {
                if (TryResolveLoadedWall(server, out var resolved)) return resolved;
                ReleaseWallPress();
                return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(cut, DigFillRules.FillWatchCutShape(_presses, pressingNow, DigFillRules.FillElapsed(_debtSettleStart, now))));
            }
        }
        if (have < _before && FillMode && _target.HasValue) return FillTick(server, now);   // crossfill X3
        if (AIPlaces.WentDown(_before, have, _facility, _presses, _tookThen, _facility ? PlacingTick(server, player) : 0, () => Stands(server)))
        {
            _walk.Stop();
            if (AIBoatRules.IsSupportedBoat((int)_item))
            {
                if (_presses == 0) return Finish(SkillStatus.Failed, "보트 배치 입력 전에 가방 수량이 바뀜");
                if (AIBoat.ConfirmLaunch(server, _launch, now))
                    return Placed(server, $"{_item} 진수{SpotText()}");
                if (now - _pressAt > 2.5f)
                    return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"보트 {_item} 배치 후 2.5초 내 ({_spot.anchor.x},{_spot.anchor.y}) 칸에서 신규 보트를 확인하지 못함", "보트 배치 후 #초 내 (#,#) 칸에서 신규 보트를 확인하지 못함"));
                return BodyInput.Idle;
            }
            // a chest has no recipe list: judged by a new chest of that kind in view within 3 tiles (not one that stood
            // there before, e.g. the host's), which becomes this character's own chest (AIBase, 생활-기지)
            if (AIBase.IsChestItem(server, _item))
            {
                var chs = AIBase.ChestsInView(server, player).FindAll(c => c.id == _item && c.dist <= 3f && !_chestsBefore.Contains(c.entity));
                var ch = chs.Find(c => OnSpot(c.pos)) ?? (chs.Count > 0 ? chs[0] : null);   // the one on the spot first: another member may have put one down beside it
                if (ch != null && AIMemSql.On) AIMemSql.Placed(server, ch.entity, ch.id, ch.pos, false);   // 기억 SQLite B3 W7 (on unless AIPlayers/memsql.off): the chest just placed (moved here — the same MovedOrigin as below —: nothing, D6)
                if (ch != null && AITestSwitches.ChestSortActive) { var ct = AIBody.TileOf(ch.pos); AIShare.ChestPlaced(ct.x, ct.y, !Judged && AIPlaceGoal.ChestsLeftAfterOne(server, player, _item)); }   // 상자분류정리 K3 2-3: the base's placing mark ends with the goal's last chest
                if (ch != null) { bool mo = AIBasePlan.MovedOrigin(AIBody.TileOf(ch.pos), _item); AIBase.NoteOpened(server, ch.entity, !mo); AIPlacedObjectBook.Note(_item, ch.pos, mo); return Placed(server, $"{_item} 놓음 ({ch.pos.x:F0},{ch.pos.z:F0}) {ch.dist:F1}칸{SpotText()}"); }   // 기지 설계 ②단계 N0: the placed-object ledger (always on; logs, never throws)
                if (now - _pressAt > 2f) ObserveOnce("pending-1", $"가방에서 {_item}이 줄었으나 근처에 보이지 않음");
                return BodyInput.Idle;
            }
            // a cooking pot: a new pot of that kind within 3 tiles (not one that stood there before) is remembered at once
            // (AICook, 먹거리 자급 3; every pot seen is remembered and shared)
            if (AICook.IsPotItem(server, _item))
            {
                var pvs = AICook.PotsInView(server, player).FindAll(p => p.id == _item && p.dist <= 3f && !_chestsBefore.Contains(p.entity));
                var pv = pvs.Find(p => OnSpot(p.pos)) ?? (pvs.Count > 0 ? pvs[0] : null);
                if (pv != null && AIMemSql.On) AIMemSql.Placed(server, pv.entity, pv.id, pv.pos, true);   // 기억 SQLite B3 W7 (on unless memsql.off): the pot (a station)
                if (pv != null) { bool mo = AIBasePlan.MovedOrigin(AIBody.TileOf(pv.pos), _item); if (!mo) { AICook.NotePlaced(server, pv.entity); AIMemory.NotePlaced(pv.id, pv.pos); } AIPlacedObjectBook.Note(_item, pv.pos, mo); return Placed(server, $"{_item} 놓음 ({pv.pos.x:F0},{pv.pos.z:F0}) {pv.dist:F1}칸{SpotText()}"); }
                if (now - _pressAt > 2f) ObserveOnce("pending-2", $"가방에서 {_item}이 줄었으나 근처에 새 솥이 보이지 않음");
                return BodyInput.Idle;
            }
            // 실게임3 R-a: the station just placed — not one of this kind that stood in view before (an old anvil 1.4 tiles
            // away was named), the one on the chosen footprint first (AIPlaces.NewPlacedIndex)
            var sts = AIPlaceGoal.IsPowerSourceFacility(server, _item)
                ? AIPlaceGoal.PowerFacilitiesInView(server, player).FindAll(s => s.id == _item)
                : AICraft.StationsInView(server, player).FindAll(s => s.id == _item);
            var stBefore = new bool[sts.Count]; var stOn = new bool[sts.Count]; var stDist = new float[sts.Count];
            for (int si = 0; si < sts.Count; si++)
            {
                stBefore[si] = _chestsBefore.Contains(sts[si].entity);
                stOn[si] = OnSpot(sts[si].pos);
                stDist[si] = sts[si].dist;
            }
            int sti = AIPlaces.NewPlacedIndex(stBefore, stOn, stDist, 3f);
            var st = sti >= 0 ? sts[sti] : null;
            if (st != null && AIMemSql.On) AIMemSql.Placed(server, st.entity, st.id, st.pos, true);   // 기억 SQLite B3 W7 (on unless memsql.off): the station
            if (st != null && _item == ObjectID.SalvageAndRepairStation) AIFirstRepair.Placed(st.pos);   // 수리대 챙기기 (설계 2.4, 중-4): the first in a base's reach and the host notice (an AI's own, not a person's moved here) — nothing with firstrepair.off
            if (st != null) { bool mo = AIBasePlan.MovedOrigin(AIBody.TileOf(st.pos), _item); if (!mo) AIMemory.NotePlaced(st.id, st.pos); AIPlacedObjectBook.Note(_item, st.pos, mo); return Placed(server, $"{_item} 놓음 ({st.pos.x:F0},{st.pos.z:F0}) {st.dist:F1}칸{SpotText()}"); }
            // anything else (코어-안전지대 단계 1: wall blocks, wood wall, fence, floor, door, fence gate, torch): the tile
            // layer or a new object of that kind on the chosen footprint
            if (_spot != null && AIPlaceSpot.PlacedAt(server, _item, _spot.anchor, _spot.size, _sameBefore, _layersBefore, out string what))
            {
                try { AIEdge.NotePlaced(server, _item, _spot.anchor); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge: note placed failed", e); }
                AIPlacedWallBook.Note(server, _item, _spot.anchor);   // 기지 설계 B2: a wall tile item → the world's placed-wall ledger (always on; logs, never throws)
                return Placed(server, $"{_item} 놓음: {what}{SpotText()}");
            }
            if (now - _pressAt > 2f) ObserveOnce("pending-3", $"가방에서 {_item}이 줄었으나 고른 칸{(_spot != null ? $" ({_spot.anchor.x},{_spot.anchor.y})" : "")}에 보이지 않음");
            return BodyInput.Idle;
        }
        if (now - StartTime > 30f) ObserveOnce("pending-4", "30초 안에 놓지 못함");
        float3 me = AIBody.Pos(server, player);
        float2 aim = AIPlaceSpot.AimPoint(_spot);
        // live-run fix 8: a tile placed from a given stand only is placed from that side (in reach from the other side is
        // not enough: the door went in from outside); the stand of the chosen option is where it is placed from
        bool sideOk = !_standOnly || AIBaseGuard.OnStandSide((_spot.anchor.x, _spot.anchor.y), (_spot.stand.x, _spot.stand.y), me.x, me.z);
        bool reach = AIPlaceSpot.InReach(_spot, me) && sideOk;
        // 합치기 전 수정 1 (검수 D4): a press in flight goes on while the body stays in reach; otherwise the walk to the stand
        // (until it arrives, within 0.35) and then standing still on the stand centre — the press only with the body still
        // in the press window (AIPlaceGrid.PressStep: the door step's settle, AISettle). The old end "step onto the centre
        // within 0.06" swung round it at full-speed steps and failed "설 칸에 왔지만 닿지 않음" (22-짧은확인 t=616.6, 769.4).
        bool pressing = _pressAt >= 0f && now - _pressAt <= 0.8f && reach;
        if (!pressing)
        {
            if (!_settleOn && (!reach || _walk.Active))
            {
                if (!_walk.Active) _walk.Start(server, player, _spot.stand, 0.35f, now);
                var ns = _walk.Step(server, player, now, out var walkIn, arriveNow: !_settleOn && reach, holdSlot: _slot);
                if (ns == WalkStatus.Failed) return Retry(server, player, "설 칸으로 못 감: " + _walk.FailReason, _walk.Words("설 칸으로 못 감: "), _walk.FailCode);
                if (now - _lastLog >= 1f) { _lastLog = now; AIPlayerSpikeMod.Log($"SKILL 놓기: walking to stand ({_spot.stand.x},{_spot.stand.y}) for ({_spot.anchor.x},{_spot.anchor.y})"); }
                if (ns != WalkStatus.Arrived) return walkIn;
                _walk.Stop();
            }
            if (!_settleOn) { _settleOn = true; _press = new PlacePressState(); if (_debtSettleStart < 0f) _debtSettleStart = now; }
            if (!reach && math.distance(me.xz, (float2)_spot.stand) > 1.5f) { _settleOn = false; return new BodyInput { slot = _slot }; }   // pushed away: walk again
            var po = AIPlaceGrid.PressStep(_press, _spot.anchor.x, _spot.anchor.y, _spot.size.x, _spot.size.y, _spot.stand.x, _spot.stand.y, me.x, me.z, sideOk, now);
            if (!string.IsNullOrEmpty(po.observation)) ObserveOnce("place-stand", po.observation);
            if (po.fail != null) return Retry(server, player, po.fail);
            if (!po.press) return new BodyInput { move = new float2(po.mx, po.my), slot = _slot, nudge = po.nudge };
        }
        if (PlanSlot && !pressing && !AIBasePlanPlace.ClaimPlacement(_item, _spot.anchor, server))
        {
            Status = SkillStatus.Cancelled;
            Reason = "기지 설계 자리가 바뀌었거나 다른 멤버가 사용 중";
            return BodyInput.Idle;
        }
        // press (held 0.5 s), release, up to 3 presses per spot
        if (_pressAt < 0f) _pressAt = now;
        float t = now - _pressAt;
        if (t > 0.8f)
        {
            if (_presses >= 3)
            {
                if (FillMode && _target.HasValue)
                {
                    var pv = FillNow(server);
                    if (pv == AIFillCross.Press.AlreadyFilled)
                    {
                        ReleaseWallPress(true);
                        return Finish(SkillStatus.Done, AIFillCross.PressWords(pv), SkillEnd.TargetGone);
                    }
                }
                else if (!FillMode && _target.HasValue && AIPlaceSpot.IsWallTileItem(_item)
                    && TryResolveLoadedWall(server, out var wallDone))
                {
                    return wallDone;
                }
                bool bodyNear = false;
                try { bodyNear = AIObjects.BodyNear(server, player, _spot.anchor); } catch { }
                AIPlaceSpot.NoteRefused(server, player, _item, _spot.anchor, now);
                ReleaseWallPress();
                PressRefused = true;
                if (bodyNear) BodyBlocked = true;
                else if (FillMode) FillCellFault = true;
                return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(
                    $"고른 칸 ({_spot.anchor.x},{_spot.anchor.y})에 3번 눌렀으나 놓임을 확인하지 못함{(bodyNear ? " (1.2칸 안에 사람·가축·적이 있음)" : "")}",
                    "고른 칸 (#,#)에 #번 눌렀으나 놓임을 확인하지 못함" + (bodyNear ? " (#칸 안에 사람·가축·적이 있음)" : ""),
                    $"({_spot.anchor.x},{_spot.anchor.y})"));
            }
            _pressAt = now; _pressSent = false; t = 0f;
        }
        bool secondary = t > 0.05f && t < 0.55f;
        if (secondary && !_pressSent && FillMode && _target.HasValue)
        {
            // crossfill X3 (M2): read right before the press — someone filled it (or my last press shows late): done, no press (a press on the
            // ground just made stands a wall: the game allows a wall right after a ground)
            if (GroundFix && WaterTop(server)) { WaterStop = true; ReleaseWallPress(); return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"({_target.Value.x},{_target.Value.y})에 물이 참 — 메우지 않음", "(#,#)에 물이 참 — 메우지 않음", $"({_target.Value.x},{_target.Value.y})")); }
            var pv = FillNow(server);
            if (pv == AIFillCross.Press.AlreadyFilled) { ReleaseWallPress(true); return Finish(SkillStatus.Done, AIFillCross.PressWords(pv), SkillEnd.TargetGone); }
            if (pv != AIFillCross.Press.Press) { TileFault = true; ReleaseWallPress(); return Finish(SkillStatus.Failed, AIFillCross.PressWords(pv)); }
        }
        if (secondary && !_pressSent && _presses == 0 && !FillMode && _target.HasValue && AIPlaceSpot.IsWallTileItem(_item) && new AITileReader(server).HasWall(_target.Value, out _, out _, out _))
        {
            ReleaseWallPress();
            TileFault = true;
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"{_item} 놓을 칸 ({_target.Value.x},{_target.Value.y})에 이미 벽이 있음", $"{_item} 놓을 칸 (#,#)에 이미 벽이 있음", $"({_target.Value.x},{_target.Value.y})"), SkillEnd.TargetGone);
        }
        if (secondary && _blocksPassage && _wallPressWorld == null)
        {
            var press = WallPresses.GetValue(server, _ => new WallPress());
            if (now < press.Until)
            {
                _pressAt = now - 0.05f;
                secondary = false;
            }
            else
            {
                // Read live access immediately before the actual input. Keep the world window through server settlement.
                var access = AIBasePlan.WallAccess(server, player, new AITileReader(server), fresh: true);
                var live = new AITileReader(server);
                if (!(GroundFix && FillMode && AIPlaceSpot.GroundFixPress(live, _spot.anchor, _item)) && access.Blocks(_spot.anchor.x, _spot.anchor.y, _spot.size.x, _spot.size.y))
                    return Retry(server, player, AIBaseWiden.KeepOpenWhy + "라 비워 둠");
                press.Owner = this;
                press.Until = _pressAt + 0.8f;
                _wallPressWorld = server;
            }
        }
        if (secondary && !_pressSent)
        {
            _pressSent = true;
            _before = Math.Max(_before, have);   // what the bag picked up on the way counts: one less than now is this press taken
            if (_presses == 0) _tookThen = PlacingTick(server, player);
            _presses++;
            if (AIBoatRules.IsSupportedBoat((int)_item))
                _launch = AIBoat.BeginLaunch(server, player, _item, _spot.anchor, _sameBefore, now);
            AIPlayerSpikeMod.Log($"SKILL 놓기: aim at ({aim.x:F1},{aim.y:F1}) press #{_presses} from ({me.x:F2},{me.z:F2}), {(_press != null ? _press.pressDist : -1f):F2} off the tile, standing still");
        }
        return new BodyInput { slot = _slot, face = AIBody.DirTo(me, aim), aim = true, hasPoint = true, point = aim, secondary = secondary };
    }

    // the tick at which the game last took a placing of this player (0: none, or not read)
    private static uint PlacingTick(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.HasComponent<PlacementCD>(player)) return 0;
        var t = em.GetComponentData<PlacementCD>(player).timeSincePlaced;
        return t.isRunning ? t.startTick.SerializedData : 0;
    }
    // a new object of the item stands on the spot
    private bool Stands(World server) => _spot != null && AIPlaceSpot.EntityOn(server, _item, _spot.anchor, _spot.size, _sameBefore) != Entity.Null;
    private bool OnSpot(float3 pos)
    {
        if (_spot == null) return false;
        int2 t = AIBody.TileOf(pos);
        return t.x >= _spot.anchor.x && t.y >= _spot.anchor.y && t.x < _spot.anchor.x + _spot.size.x && t.y < _spot.anchor.y + _spot.size.y;
    }

    // the ground fix: the target's top is water (not lava) now
    private bool WaterTop(World server) { var top = new AITileReader(server).Top(_target.Value); return top.tileType == TileType.water && top.tileset != AIFillCross.LavaTileset; }
    // crossfill X3: the fill tile now (before a press)
    private AIFillCross.Press FillNow(World server)
    {
        var layers = new List<TileCD>(8); new AITileReader(server).Read(_target.Value, out var c, layers);
        return AIFillCross.Before(c.Walkable, c.HasWall, AIPlaceSpot.GroundOrBridge(layers), AIPlaceSpot.FillKindOf(c) != FillKind.None);
    }
    // crossfill X3 (M2·M4): the bag has one less — done when the tile is walkable with no wall layer (no record: not a placed wall, an edge
    // wall, a goal's or a design slot's placing); a wall stood there: failed (the next plan digs it); else wait (the watch cuts: TunnelSkill)
    private BodyInput FillTick(World server, float now)
    {
        _walk.Stop();
        var t = _target.Value;
        new AITileReader(server).Read(t, out var c);
        if (AIFillCross.Filled(c.Walkable, c.HasWall)) { ReleaseWallPress(true); return Finish(SkillStatus.Done, $"{_item}(으)로 ({t.x},{t.y}) 메움"); }
        if (c.HasWall) { ReleaseWallPress(); FillCellFault = true; return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"메운 칸 ({t.x},{t.y})에 벽이 섬(바닥 뒤 다시 누름 또는 바닥 위 물)", "메운 칸 (#,#)에 벽이 섬(바닥 뒤 다시 누름 또는 바닥 위 물)", $"({t.x},{t.y})")); }
        if (_lessAt < 0f) _lessAt = now;
        if (AIFillCross.SettleFailed(now - _lessAt, false)) { ReleaseWallPress(); FillCellFault = true; return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"블록이 줄었으나 {AIFillCross.SettleSeconds:0.#}초 안에 ({t.x},{t.y})가 걷는 칸이 되지 않음(용암이 남았거나 다른 칸에 놓임)", "블록이 줄었으나 #초 안에 (#,#)가 걷는 칸이 되지 않음(용암이 남았거나 다른 칸에 놓임)", $"({t.x},{t.y})")); }
        if (now - _pressAt > 2f) ObserveOnce("pending-fill", $"가방에서 {_item}이 줄었으나 ({t.x},{t.y})가 아직 걷는 칸이 아님");
        return BodyInput.Idle;
    }

    private string SpotText() => _spot == null ? "" : $" · 고른 자리 ({_spot.anchor.x},{_spot.anchor.y}) {_spot.why}";

    // 제작대-놓기: every placing this skill saw done is noted for the place goal's end check (AIPlaceGoal.GoalDone)
    private BodyInput Placed(World server, string text)
    {
        ReleaseWallPress(true);
        if (_spot != null) AIPlaceGoal.NotePlaced(_item, _spot.anchor);
        if (_spot != null) AIBasePlanPlace.NotePlaced(server, _item, _spot.anchor);
        return Finish(SkillStatus.Done, text);
    }

    private void ReleaseWallPress(bool confirmed = false)
    {
        if (_wallPressWorld == null) return;
        if (WallPresses.TryGetValue(_wallPressWorld, out var press) && press.Owner == this)
        {
            press.Owner = null;
            if (confirmed) press.Until = 0f;
        }
        _wallPressWorld = null;
    }

    public override void Cleanup(World server)
    {
        ReleaseWallPress();
        _walk.Stop();
        if (_launch == null) return;
        AIBoat.ConfirmLaunch(server, _launch, UnityEngine.Time.realtimeSinceStartup);
        if (Status != SkillStatus.Done) AIBoat.MarkInterrupted(_launch);
    }
}
