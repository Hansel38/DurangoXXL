using System;
using System.Collections.Generic;
using Durango.Network;
using Messages;
using Shared.Chat;

namespace Durango.Online;

/// <summary>
/// Message handlers for the separate Radiotower TCP connection.
/// This deliberately does not construct a Player or attach the socket to a World.
/// </summary>
internal static class RadiotowerSession
{
    private const string FollowUnavailableText = "Sistem follow/block belum tersedia di server ini";
    private const string ConversationUnavailableText = "Sistem percakapan pribadi belum tersedia di server ini";

    public static void Register(Connection connection, PlayerContext context)
    {
        // Chat history is not persisted by this server yet. Return a valid empty result
        // so the client can finish its Radiotower Ready sequence.
        connection.Recv(delegate(GetLatestChatLog msg, PacketHeader header)
        {
            connection.Send(new ChatLogs { Logs = Array.Empty<Message_>() }, header.Seq);
        });

        // Follow/block storage is not implemented across players. Return explicit failure
        // instead of silently dropping requests or pretending they succeeded.
        connection.Recv(delegate(Follow msg, PacketHeader header)
        {
            connection.Send(new Abort { Text = FollowUnavailableText }, header.Seq);
        });
        connection.Recv(delegate(Unfollow msg, PacketHeader header)
        {
            connection.Send(new Abort { Text = FollowUnavailableText }, header.Seq);
        });
        connection.Recv(delegate(Block msg, PacketHeader header)
        {
            connection.Send(new Abort { Text = FollowUnavailableText }, header.Seq);
        });
        connection.Recv(delegate(Unblock msg, PacketHeader header)
        {
            connection.Send(new Abort { Text = FollowUnavailableText }, header.Seq);
        });

        // Private conversations require a shared chat-room service; do not report success.
        connection.Recv(delegate(InviteToConversation msg, PacketHeader header)
        {
            connection.Send(new Abort { Text = ConversationUnavailableText }, header.Seq);
        });
        connection.Recv(delegate(ExitConversation msg, PacketHeader header)
        {
            // The client removes the conversation locally before sending this notification.
        });
        connection.Recv(delegate(ToggleConversationNotification msg, PacketHeader header)
        {
            // The client owns this preference locally; there is no server-side room to update.
        });

        // Persist clan-channel notification preferences in the same PlayerContext field used
        // by the gameplay-side handler. The chat connection has no Player.ContextChanged event,
        // so save the context directly when it belongs to a persistent character slot.
        Dictionary<ChannelType, bool> channelNotifications = null;
        connection.Recv(delegate(ToggleClanNotification msg, PacketHeader header)
        {
            channelNotifications = msg.ChannelNotificationsEnabled;
            var saved = new Dictionary<int, bool>();
            if (channelNotifications != null)
            {
                foreach (var pair in channelNotifications)
                {
                    saved[(int)pair.Key] = pair.Value;
                }
            }
            context.ClanChannelNotifications = saved;
            context.Save();
        });

        connection.Recv(delegate(GetClanNotificationEnabled msg, PacketHeader header)
        {
            if (channelNotifications == null && context.ClanChannelNotifications is { Count: > 0 })
            {
                channelNotifications = new Dictionary<ChannelType, bool>();
                foreach (var pair in context.ClanChannelNotifications)
                {
                    channelNotifications[(ChannelType)pair.Key] = pair.Value;
                }
            }

            connection.Send(new ToggleClanNotification
            {
                ChannelNotificationsEnabled = channelNotifications ?? new Dictionary<ChannelType, bool>()
            }, header.Seq);
        });

        // The server has no separate per-clan chat room, but the client sends this
        // notification without waiting for a reply after a clan change.
        connection.Recv(delegate(ResubscribeClanChannel msg, PacketHeader header)
        {
        });
    }
}
