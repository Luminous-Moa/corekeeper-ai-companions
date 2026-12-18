// Single source of truth for hostile-enemy and friendly/player-owned faction filtering.
using Unity.Entities;

public static class AIEnemyFilter
{
    internal static bool IsFriendlyOrNonPlayerHittingFaction(EntityManager em, Entity e, Entity player = default)
    {
        if (!em.HasComponent<FactionCD>(e)) return false;
        var fac = em.GetComponentData<FactionCD>(e);
        switch (fac.faction)
        {
            case FactionID.Player:
            case FactionID.PlayerMinion:
            case FactionID.AttacksAllButNotPlayer:
            case FactionID.Neutral:
            case FactionID.Merchant:
            case FactionID.CanOnlyBeAttackedByPlayerOrExplosion:
                return true;
        }
        if (player != Entity.Null && em.Exists(player) && em.HasComponent<FactionCD>(player))
        {
            var pFac = em.GetComponentData<FactionCD>(player);
            if (fac.HasBefriendedFaction(pFac)) return true;
        }
        if (fac.factionsLookUp.IsCreated && fac.faction != FactionID.None)
        {
            int idx = (int)fac.faction;
            ref var mask = ref fac.factionsLookUp.Value.canAttackBitMask;
            if (idx >= 0 && idx < mask.Length && (mask[idx] & (1UL << (int)FactionID.Player)) == 0UL)
                return true;
        }
        return false;
    }

    internal static bool IsPlayerOwnedOrFriendly(EntityManager em, Entity e, Entity player = default)
    {
        if (em.HasComponent<OwnerReferenceCD>(e))
        {
            Entity owner = em.GetComponentData<OwnerReferenceCD>(e).owner;
            if (owner != Entity.Null && em.Exists(owner) && em.HasComponent<PlayerGhost>(owner))
                return true;
        }
        return IsFriendlyOrNonPlayerHittingFaction(em, e, player);
    }

    public static bool IsHostileEnemy(EntityManager em, Entity e, Entity player = default)
    {
        if (e == Entity.Null || !em.Exists(e)) return false;
        if (em.HasComponent<CattleCD>(e) || em.HasComponent<MountCD>(e) || em.HasComponent<PetCD>(e) || em.HasComponent<CritterCD>(e))
            return false;
        if (em.HasComponent<ObjectDataCD>(e))
        {
            var od = em.GetComponentData<ObjectDataCD>(e);
            if (od.objectID == ObjectID.TrainingDummy) return false;
            var info = PugDatabase.GetObjectInfo(od.objectID, od.variation);
            if (info != null && info.objectType == ObjectType.TrainingDummy) return false;
        }
        if (IsPlayerOwnedOrFriendly(em, e, player)) return false;
        return true;
    }
}
