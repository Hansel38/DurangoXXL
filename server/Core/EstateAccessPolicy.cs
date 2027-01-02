using System;
using System.Collections.Generic;
using EstateAccessRights = Shared.Estate.AccessRights;
using FriendType = Shared.Player.FriendType;

namespace Durango.Online;

/// <summary>
/// Resolves the estate license's three visitor groups against the owner's current
/// social and clan data. Missing group/role entries fail closed.
/// </summary>
public static class EstateAccessPolicy
{
    private const int AllRightsMask =
        (int)(EstateAccessRights.Enter |
              EstateAccessRights.UseFacility |
              EstateAccessRights.Give |
              EstateAccessRights.Take |
              EstateAccessRights.Occupy |
              EstateAccessRights.Destruct);

    public static bool Allows(
        EstateRecord estate,
        PlayerContext owner,
        PlayerContext visitor,
        SocialRegistry social,
        EstateAccessRights required,
        bool requireAny = false)
    {
        if (estate == null || visitor == null ||
            string.IsNullOrWhiteSpace(estate.OwnerId) ||
            string.IsNullOrWhiteSpace(visitor.EntityId) ||
            (required & ~((EstateAccessRights)AllRightsMask)) != 0 ||
            required == EstateAccessRights.None)
        {
            return false;
        }

        // The registered land owner always retains full control.
        if (string.Equals(estate.OwnerId, visitor.EntityId, StringComparison.Ordinal))
            return true;

        // We need the real owner's current clan and role data to classify a visitor.
        // If the owner context is unavailable, do not guess whether the visitor is
        // a clan member, friend, or outsider.
        if (owner == null ||
            !string.Equals(owner.EntityId, estate.OwnerId, StringComparison.Ordinal))
        {
            return false;
        }

        EstateAccessRights granted;
        string ownerClanId = owner.AppearPlayer.Member.ClanId;
        string visitorClanId = visitor.AppearPlayer.Member.ClanId;

        // A clan member is evaluated by their current clan role first. The friend
        // table is consulted only when the visitor is not in the owner's clan.
        if (!string.IsNullOrWhiteSpace(ownerClanId) &&
            string.Equals(ownerClanId, visitorClanId, StringComparison.Ordinal))
        {
            int roleId = visitor.AppearPlayer.Member.RoleId;
            if (roleId < 0 ||
                estate.AccessForClanMembers == null ||
                !estate.AccessForClanMembers.TryGetValue(roleId, out int roleRights))
            {
                return false;
            }

            granted = (EstateAccessRights)(roleRights & AllRightsMask);
        }
        else
        {
            FriendType friendType = social?.GetFriendType(estate.OwnerId, visitor.EntityId)
                                    ?? FriendType.Invalid;
            if (friendType == FriendType.JustFriend || friendType == FriendType.BestFriend)
            {
                if (estate.AccessForFriends == null ||
                    !estate.AccessForFriends.TryGetValue((int)friendType, out int friendRights))
                {
                    return false;
                }

                granted = (EstateAccessRights)(friendRights & AllRightsMask);
            }
            else
            {
                granted = (EstateAccessRights)((estate.AccessForOthers ?? 0) & AllRightsMask);
            }
        }

        return requireAny
            ? (granted & required) != EstateAccessRights.None
            : (granted & required) == required;
    }

    /// <summary>
    /// Requires every claimed estate touched by an artifact footprint to grant the
    /// requested rights. Unclaimed footprint cells do not grant access to a claimed
    /// estate, and missing estate/owner records fail closed.
    /// </summary>
    public static bool AllowsFootprint(
        IEnumerable<(EstateRecord Estate, PlayerContext Owner)> footprintEstates,
        string artifactOwnerId,
        PlayerContext visitor,
        SocialRegistry social,
        EstateAccessRights required,
        bool requireAny = false,
        bool allowUnclaimed = false,
        bool requireEstateOwnerOwnsArtifact = false)
    {
        bool hasClaimedEstate = false;
        if (footprintEstates != null)
        {
            foreach ((EstateRecord estate, PlayerContext owner) in footprintEstates)
            {
                hasClaimedEstate = true;
                if (estate == null) return false;
                if (requireEstateOwnerOwnsArtifact &&
                    !string.Equals(estate.OwnerId, artifactOwnerId, StringComparison.Ordinal))
                {
                    return false;
                }

                if (!Allows(estate, owner, visitor, social, required, requireAny))
                    return false;
            }
        }

        return hasClaimedEstate || allowUnclaimed;
    }

    public static int NormalizeRights(EstateAccessRights rights) =>
        (int)rights & AllRightsMask;

    public static Dictionary<int, int> NormalizeFriendRights(
        IDictionary<FriendType, EstateAccessRights> rights)
    {
        if (rights == null) return null;

        var normalized = new Dictionary<int, int>();
        foreach (KeyValuePair<FriendType, EstateAccessRights> pair in rights)
        {
            if (pair.Key != FriendType.JustFriend && pair.Key != FriendType.BestFriend)
                continue;

            normalized[(int)pair.Key] = NormalizeRights(pair.Value);
        }
        return normalized;
    }

    public static Dictionary<int, int> NormalizeClanRights(
        IDictionary<int, EstateAccessRights> rights)
    {
        if (rights == null) return null;

        var normalized = new Dictionary<int, int>();
        foreach (KeyValuePair<int, EstateAccessRights> pair in rights)
        {
            if (pair.Key < 0) continue;
            normalized[pair.Key] = NormalizeRights(pair.Value);
        }
        return normalized;
    }
}
