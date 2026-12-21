// AITileBlockerRules — Unity-free generic classification and formatting for whatever blocks a tile action.
using System;
using System.Collections.Generic;
using Unity.Mathematics;

public enum TileBlockerKind
{
    None,
    MovableEntity,
    Root,
    StaticObject,
    Terrain,
}

public struct TileBlockerInfo
{
    public TileBlockerKind Kind;
    public string Name;
    public string Reason;
    public bool IsSeederExempt;

    public bool IsBlocked => Kind != TileBlockerKind.None;
    public bool IsTransient => Kind == TileBlockerKind.MovableEntity;

    public static readonly TileBlockerInfo None = new TileBlockerInfo
    {
        Kind = TileBlockerKind.None,
        Name = "",
        Reason = "",
        IsSeederExempt = false,
    };

    public static TileBlockerInfo Of(TileBlockerKind kind, string name, string reason = null, bool isSeederExempt = false)
    {
        string n = name ?? "";
        string r = !string.IsNullOrEmpty(reason) ? reason : DefaultReason(kind, n);
        return new TileBlockerInfo { Kind = kind, Name = n, Reason = r, IsSeederExempt = isSeederExempt };
    }

    public static string DefaultReason(TileBlockerKind kind, string name)
    {
        string label = string.IsNullOrEmpty(name) ? "개체" : name;
        switch (kind)
        {
            case TileBlockerKind.MovableEntity: return label + "(이동 개체) 점유";
            case TileBlockerKind.Root: return label + "(큰 뿌리) 점유";
            case TileBlockerKind.StaticObject: return label + "(설치물/장애물) 점유";
            case TileBlockerKind.Terrain: return string.IsNullOrEmpty(name) ? "지형 조건 불일치" : name;
            default: return "";
        }
    }
}

public static class AITileBlockerRules
{
    // Classifies an in-view live entity on a tile solely by its ECS/game capabilities (no species or ObjectID hardcoding).
    public static TileBlockerKind ClassifyEntity(
        bool isPlayerGhost,
        bool isPlantOrGrowing,
        bool isRoot,
        bool hasPhysicsCollider,
        bool hasPhysicsVelocity,
        bool hasFaction,
        bool isMovableRole,
        bool isPlaceablePrefab,
        bool isDestructible)
    {
        if (isPlantOrGrowing)
            return TileBlockerKind.None;
        if (isRoot)
            return TileBlockerKind.Root;
        if (isPlayerGhost || isMovableRole || (hasPhysicsVelocity && !isPlaceablePrefab))
            return TileBlockerKind.MovableEntity;
        if (hasFaction && !isPlaceablePrefab && !isDestructible)
            return TileBlockerKind.MovableEntity;
        if (isPlaceablePrefab || hasPhysicsCollider || isDestructible)
            return TileBlockerKind.StaticObject;
        return TileBlockerKind.None;
    }

    // Whether a transient movable entity actually blocks the given farm action/tool according to game placement handlers.
    // Watering, hoeing, hoe-harvesting, and filling are not blocked by movable entities; hand planting is blocked by any
    // movable entity; seeder planting skips player/critter/pet (IsSeederExempt) but is blocked by other movable entities.
    public static bool TransientBlocksAction(TileBlockerInfo info, string act, bool useSeeder = false)
    {
        if (!info.IsTransient) return false;
        if (act == "plant") return useSeeder ? !info.IsSeederExempt : true;
        return false;
    }

    // Priority when multiple entities share one tile: MovableEntity > Root > StaticObject > Terrain > None.
    public static int Priority(TileBlockerKind kind)
    {
        switch (kind)
        {
            case TileBlockerKind.MovableEntity: return 4;
            case TileBlockerKind.Root: return 3;
            case TileBlockerKind.StaticObject: return 2;
            case TileBlockerKind.Terrain: return 1;
            default: return 0;
        }
    }

    // Separates tiles currently occupied by transient (movable) blockers that block the given action so other tiles run first.
    public static List<int2> FilterTransientBlocked(
        IList<int2> targets,
        Func<int2, TileBlockerInfo> inspect,
        string act,
        bool useSeeder,
        out List<int2> blockedTiles,
        out string summary)
    {
        blockedTiles = new List<int2>();
        summary = "";
        var open = new List<int2>();
        if (targets == null || targets.Count == 0) return open;
        if (inspect == null)
        {
            for (int i = 0; i < targets.Count; i++) open.Add(targets[i]);
            return open;
        }

        var names = new List<string>();
        for (int i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            var info = inspect(t);
            if (TransientBlocksAction(info, act, useSeeder))
            {
                blockedTiles.Add(t);
                string n = string.IsNullOrEmpty(info.Name) ? "이동 개체" : info.Name;
                if (!names.Contains(n)) names.Add(n);
            }
            else
            {
                open.Add(t);
            }
        }

        if (blockedTiles.Count > 0)
        {
            string who = names.Count == 1 ? names[0]
                : names.Count == 2 ? names[0] + "·" + names[1]
                : names[0] + " 등";
            if (blockedTiles.Count == 1)
            {
                var p = blockedTiles[0];
                summary = $"{who}이(가) ({p.x},{p.y}) 칸 점유 중";
            }
            else
            {
                var p = blockedTiles[0];
                summary = $"{who}이(가) ({p.x},{p.y}) 등 {blockedTiles.Count}칸 점유 중";
            }
        }
        return open;
    }

    public static string FormatFailureDetail(string baseWhy, TileBlockerInfo blocker)
    {
        if (!blocker.IsBlocked || string.IsNullOrEmpty(blocker.Reason))
            return baseWhy ?? "";
        if (string.IsNullOrEmpty(baseWhy))
            return blocker.Reason;
        return baseWhy + " (" + blocker.Reason + ")";
    }
}
