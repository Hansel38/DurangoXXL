using System;
using System.Linq;
using Shared.Estate;
using Shared.Player;

namespace Durango.Online;

/// <summary>
/// Server-side admission policy for player-owned personal islands.
/// The client exposes exactly three visitor categories: Clan, Friend and Other.
/// Default is not a visitor category and never grants public access.
/// </summary>
public static class PersonalRegionAccessPolicy
{
    public static bool CanEnter(PlayerContext owner, PlayerContext visitor, SocialRegistry social)
    {
        if (owner == null || visitor == null ||
            string.IsNullOrWhiteSpace(owner.EntityId) ||
            string.IsNullOrWhiteSpace(visitor.EntityId))
        {
            return false;
        }

        // The owner always retains access, including when admission is closed.
        if (string.Equals(owner.EntityId, visitor.EntityId, StringComparison.Ordinal))
            return true;

        if (string.IsNullOrWhiteSpace(owner.PersonalRegionId) ||
            !owner.PersonalRegionId.StartsWith("personal_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (owner.PersonalRegionAdmission == null || owner.PersonalRegionAdmission.Count == 0)
            return false;

        string ownerClanId = owner.AppearPlayer.Member.ClanId;
        string visitorClanId = visitor.AppearPlayer.Member.ClanId;
        bool sameClan = !string.IsNullOrWhiteSpace(ownerClanId) &&
                        string.Equals(ownerClanId, visitorClanId, StringComparison.Ordinal);

        LicenseCategory category;
        if (sameClan)
        {
            // Clan membership takes precedence over friendship when assigning one category.
            category = LicenseCategory.Clan;
        }
        else
        {
            FriendType friendType = social?.GetFriendType(owner.EntityId, visitor.EntityId)
                                    ?? FriendType.Invalid;
            bool isFriend = friendType == FriendType.JustFriend ||
                            friendType == FriendType.BestFriend;
            category = isFriend ? LicenseCategory.Friend : LicenseCategory.Other;
        }

        return owner.PersonalRegionAdmission.Contains((int)category);
    }
}
