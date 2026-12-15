// AIBaseAreaGrowWatch — the tiles the people (not AI members) near the base hit, seen on the server world: the game's player attack
// writes each hit into the TileDamageBuffer singleton (PlayerAttackSystem) and the tile damage system empties it later in the same
// tick, so this system reads it between the two. A hit by one of Humans is a mark for the base range's grow round
// (AIBaseAreaGrowMarks, by "human"). AIBaseArea.GrowFrame adds it to the server world's PredictedSimulationSystemGroup once a world
// and fills Humans and HumansAt once a second; a list older than StaleSec is not read (the frame stopped filling it).
// A bomb's or a projectile's hit names the projectile, not the person: not seen here.
using System;
using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

[DisableAutoCreation]
[UpdateInGroup(typeof(Unity.NetCode.PredictedSimulationSystemGroup))]
[UpdateAfter(typeof(PlayerAttackSystem))]
[UpdateBefore(typeof(TileDamageSystem))]
public sealed partial class HumanTileHitObservationSystem : SystemBase
{
    // the people (not AI) near the base and when the list was made (Time.realtimeSinceStartup); a list older than StaleSec is not read
    internal static readonly HashSet<Entity> Humans = new HashSet<Entity>();
    internal static float HumansAt = -1f;
    internal const float StaleSec = 2f;
    // an exception seen in this world: off until the world changes (AIBaseArea.GrowReset)
    internal static bool Broken;
    // the first hits logged (the watch seen working in a live run)
    internal const int HitLines = 20;
    internal static int HitLogged;
    EntityQuery _buffer;

    protected override void OnCreate()
    {
        _buffer = GetEntityQuery(ComponentType.ReadOnly<TileDamageBuffer>());
    }

    protected override void OnUpdate()
    {
        if (Broken || Humans.Count == 0 || UnityEngine.Time.realtimeSinceStartup - HumansAt > StaleSec) return;
        try
        {
            if (_buffer.IsEmptyIgnoreFilter) return;
            var buf = EntityManager.GetBuffer<TileDamageBuffer>(_buffer.GetSingletonEntity(), true);
            float now = UnityEngine.Time.realtimeSinceStartup;
            for (int i = 0; i < buf.Length; i++)
            {
                var hit = buf[i];
                if (!Humans.Contains(hit.causedByEntity)) continue;
                if (AIBaseAreaGrowMarks.Add(hit.position.x, hit.position.y, "human", now) && HitLogged < HitLines)
                {
                    HitLogged++;
                    AIPlayerSpikeMod.Log($"BASEAREA grow hit ({hit.position.x},{hit.position.y})");
                }
            }
        }
        catch (Exception e) { Broken = true; Humans.Clear(); AIPlayerSpikeMod.LogError("basearea grow: tile hit watch off for this world", e); }
    }
}
