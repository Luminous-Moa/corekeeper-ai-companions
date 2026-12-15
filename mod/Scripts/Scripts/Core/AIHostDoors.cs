// HostDoorBook — the host doors each AI character saw (호스트 문 채집, HEAD 결정 2026-11-15; 사용자 결정 "사용자 문도 당연히
// 지나갈 수 있어야지"). A host door is a door that is not this character's own (AIEdge.IsWalkDoorTile) and that it saw in view;
// the walk opens, passes and closes it — 호스트 문 모든 걸음 (사용자 결정 2026-11-16): in every walk, no rules gate (AIBrain.MoveScriptHostDoor →
// AIEdge.ExtraWalkDoor / ExtraWalkDoorTiles). Before this it was kept in the move run (MoveScriptRun.HostDoors, 이동탐험 커밋 5)
// and looked at in the move rules' frame only, so a gather step neither saw nor passed one.
//  - per character (member id) and world, apart from any step's run: a step's end, a new goal or no move run at all keep it;
//  - 호스트문채집 검수 1 M1: the world is part of the key — a door seen in another world is never read here (Pass false, not in
//    Tiles), whatever reads the book first after the world changed (the planner, the walk, the look); back in that world its
//    doors are there again (a door gone since is forgotten by the look, as in one world);
//  - the callers pass inCharge true now (every walk); false stays for a caller that wants none (Pass false, Tiles empty);
//  - the look's clock (LookSeconds) is the character's, so a second caller in the same frame does not look again.
// Unity-free (core-tests MVG 호스트 문 채집 / 모든 걸음); the look itself (which doors are in view) is AIBrain.MoveLookHostDoors, every body frame.
using System;
using System.Collections.Generic;
using Unity.Mathematics;

public sealed class HostDoorBook
{
    public const float LookSeconds = 0.5f;
    private readonly Dictionary<(string id, string world), HashSet<int2>> _by = new Dictionary<(string id, string world), HashSet<int2>>();
    private readonly Dictionary<string, float> _lookAt = new Dictionary<string, float>(StringComparer.Ordinal);
    private static readonly int2[] None = new int2[0];
    private static (string id, string world) Key(string id, string world) => (id ?? "", world ?? "");

    // a remembered host door of this character in this world, while the rules are in charge (false otherwise)
    public bool Pass(string id, string world, bool inCharge, int2 t) => inCharge && _by.TryGetValue(Key(id, world), out var m) && m.Contains(t);
    // the remembered host doors of this character in this world while the rules are in charge (none otherwise)
    public IEnumerable<int2> Tiles(string id, string world, bool inCharge) => inCharge && _by.TryGetValue(Key(id, world), out var m) ? (IEnumerable<int2>)m : None;
    // true once every LookSeconds per character (the clock is set then)
    public bool LookDue(string id, float now)
    {
        if (_lookAt.TryGetValue(id ?? "", out float at) && now - at < LookSeconds) return false;
        _lookAt[id ?? ""] = now;
        return true;
    }
    // a door seen in view in this world that is not this character's own (true: newly remembered)
    public bool Note(string id, string world, int2 t)
    {
        var k = Key(id, world);
        if (!_by.TryGetValue(k, out var m)) _by[k] = m = new HashSet<int2>();
        return m.Add(t);
    }
    // the remembered tiles of this world that are gone (seen with no door there, or now this character's own) are forgotten
    public int Forget(string id, string world, Predicate<int2> gone) => _by.TryGetValue(Key(id, world), out var m) ? m.RemoveWhere(gone) : 0;
    public int Count(string id, string world) => _by.TryGetValue(Key(id, world), out var m) ? m.Count : 0;
}
