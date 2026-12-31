using System;
using Durango.Network;
using Messages;

namespace Durango.Online;

/// <summary>
/// Frontend friend mutations backed by the persistent cluster-wide SocialRegistry.
/// The registry is authoritative; every changed online character receives a fresh Social snapshot.
/// </summary>
public partial class Player
{
    private const string SocialUnavailableText = "The social service is unavailable.";

    private enum FriendNotice
    {
        None,
        Requested,
        Accepted
    }

    private void RegisterFriendHandlers()
    {
        _connection.Recv(delegate(RequestFriend msg, PacketHeader header)
        {
            if (_socialRegistry == null)
            {
                Send(new Abort { Text = SocialUnavailableText }, header.Seq);
                return;
            }

            bool targetExists = _resolvePlayerContext?.Invoke(msg.EntityId) != null;
            ApplyFriendChange(
                _socialRegistry.RequestFriend(EntityId, msg.EntityId, targetExists),
                header.Seq, FriendNotice.Requested);
        });

        _connection.Recv(delegate(AcceptFriendRequest msg, PacketHeader header)
        {
            if (_socialRegistry == null)
            {
                Send(new Abort { Text = SocialUnavailableText }, header.Seq);
                return;
            }

            ApplyFriendChange(
                _socialRegistry.AcceptFriendRequest(EntityId, msg.EntityId),
                header.Seq, FriendNotice.Accepted);
        });

        _connection.Recv(delegate(RefuseFriendRequest msg, PacketHeader header)
        {
            if (_socialRegistry == null)
            {
                Send(new Abort { Text = SocialUnavailableText }, header.Seq);
                return;
            }

            ApplyFriendChange(
                _socialRegistry.RefuseFriendRequest(EntityId, msg.EntityId),
                header.Seq, FriendNotice.None);
        });

        _connection.Recv(delegate(CancelFriendRequest msg, PacketHeader header)
        {
            if (_socialRegistry == null)
            {
                Send(new Abort { Text = SocialUnavailableText }, header.Seq);
                return;
            }

            ApplyFriendChange(
                _socialRegistry.CancelFriendRequest(EntityId, msg.EntityId),
                header.Seq, FriendNotice.None);
        });

        _connection.Recv(delegate(RemoveFriend msg, PacketHeader header)
        {
            if (_socialRegistry == null)
            {
                Send(new Abort { Text = SocialUnavailableText }, header.Seq);
                return;
            }

            ApplyFriendChange(
                _socialRegistry.RemoveFriend(EntityId, msg.EntityId),
                header.Seq, FriendNotice.None);
        });

        _connection.Recv(delegate(SetFriendType msg, PacketHeader header)
        {
            if (_socialRegistry == null)
            {
                Send(new Abort { Text = SocialUnavailableText }, header.Seq);
                return;
            }

            ApplyFriendChange(
                _socialRegistry.SetFriendType(EntityId, msg.EntityId, msg.Type),
                header.Seq, FriendNotice.None);
        });

        _connection.Recv(delegate(GetMyFriendType msg, PacketHeader header)
        {
            Shared.Player.FriendType type = _socialRegistry?.GetFriendType(EntityId, msg.EntityId)
                ?? Shared.Player.FriendType.Invalid;
            Send(new Messages.FriendType { _FriendType = type }, header.Seq);
        });

        // These operations still require their own persistent relationship or room model.
        // Reject explicitly rather than returning success while leaving the client unchanged.
        _connection.Recv(delegate(Follow msg, PacketHeader header)
        {
            Send(new Abort { Text = "Player following is not available yet." }, header.Seq);
        });
        _connection.Recv(delegate(Unfollow msg, PacketHeader header)
        {
            Send(new Abort { Text = "Player following is not available yet." }, header.Seq);
        });
        _connection.Recv(delegate(Block msg, PacketHeader header)
        {
            Send(new Abort { Text = "Player blocking is not available yet." }, header.Seq);
        });
        _connection.Recv(delegate(Unblock msg, PacketHeader header)
        {
            Send(new Abort { Text = "Player blocking is not available yet." }, header.Seq);
        });
        _connection.Recv(delegate(InviteToConversation msg, PacketHeader header)
        {
            Send(new Abort { Text = "Private conversations are not available yet." }, header.Seq);
        });
        _connection.Recv(delegate(ExitConversation msg, PacketHeader header)
        {
        });
        _connection.Recv(delegate(ToggleConversationNotification msg, PacketHeader header)
        {
        });

        _connection.Recv(delegate(AddFavoriteRegionOwners msg, PacketHeader header)
        {
            Send(new Abort { Text = "Favorite islands are not available yet." }, header.Seq);
        });
        _connection.Recv(delegate(RemoveFavoriteRegionOwners msg, PacketHeader header)
        {
            Send(new Abort { Text = "Favorite islands are not available yet." }, header.Seq);
        });

        // The client owns this switch locally. We accept the notification without claiming
        // that a server-side preference has been persisted.
        _connection.Recv(delegate(SetSocialOptions msg, PacketHeader header)
        {
        });
    }

    private void ApplyFriendChange(SocialRegistry.OperationResult result, uint seq, FriendNotice notice)
    {
        if (result == null)
        {
            Send(new Abort { Text = "The friend operation could not be completed." }, seq);
            return;
        }
        if (!result.Success)
        {
            Send(new Abort { Text = result.Error }, seq);
            return;
        }

        _notifySocialUpdates?.Invoke(result.AffectedEntityIds);

        Player other = _resolveOnlinePlayer?.Invoke(result.OtherEntityId);
        if (other != null)
        {
            if (notice == FriendNotice.Requested)
                other.Send(new FriendRequested { EntityId = EntityId });
            else if (notice == FriendNotice.Accepted)
                other.Send(new FriendRequestAccepted { EntityId = EntityId });
        }

        SendCurrentSocialState(seq);
    }

    /// <summary>Send the authoritative friend list and request queues to this connected character.</summary>
    internal void SendCurrentSocialState(uint seq = 0)
    {
        Social snapshot = _socialRegistry?.GetSocial(EntityId) ?? new Social
        {
            FollowingEntityIds = Array.Empty<string>(),
            FriendEntities = new(),
            ReceivedFriendRequests = Array.Empty<string>(),
            SentFriendRequests = Array.Empty<string>(),
            BlockedEntityIds = Array.Empty<string>(),
            FavoriteRegionOwners = Array.Empty<string>()
        };
        Send(snapshot, seq);
    }
}
