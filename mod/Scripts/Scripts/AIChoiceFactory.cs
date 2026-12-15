// The one game-side place that turns Core choice facts into the AICandidate the body runs (scene replay 설계 3판 2.6):
// Core keeps an entity as EntRef(index, version) and a tile as two ints; the game's Entity and int2 are made back here.
// S0 frame: the common controls (S0b) are the first choices made through it; until then nothing calls Make.
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static class AIChoiceFactory
{
    public static EntRef Ref(Entity e) => e == Entity.Null ? EntRef.Null : new EntRef(e.Index, e.Version);
    public static Entity Ent(EntRef r) => r.IsNull ? Entity.Null : new Entity { Index = r.Index, Version = r.Version };

    /// <summary>The candidate of these facts.</summary>
    public static AICandidate Make(ChoiceFacts f)
    {
        return new AICandidate
        {
            kind = f.Kind,
            key = f.Key,
            entity = Ent(f.Ent),
            tile = new int2(f.TileX, f.TileY),
        };
    }
}
