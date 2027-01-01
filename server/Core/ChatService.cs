using System;
using System.Collections.Generic;
using System.Linq;
using Durango.Network;
using Durango.Utils;
using Messages;
using Shared.Chat;

namespace Durango.Online;

/// <summary>
/// Cluster-scoped router for the game's separate Radiotower connection.
/// Region messages are island-scoped; clan and party messages are membership-scoped
/// and can therefore reach members on different islands.
/// Chat history is bounded and intentionally in-memory for this first version.
/// </summary>
public sealed class ChatService
{
    public const int MaximumMessageLength = 500;
    public const int MaximumHistoryPerChannel = 100;
    public const int DefaultHistoryPageSize = 50;

    private sealed class Session
    {
        public Connection Connection;
        public PlayerContext Context;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Connection, Session> _sessions = new();
    private readonly Dictionary<string, List<Message_>> _history = new(StringComparer.Ordinal);

    public void Register(Connection connection, PlayerContext context, PartyRegistry parties,
        ClanRegistry clans, Func<PlayerContext, string> resolveRegionKey)
    {
        if (connection == null || context == null) return;

        lock (_gate)
        {
            _sessions[connection] = new Session
            {
                Connection = connection,
                Context = context
            };
        }

        connection.Recv(delegate(GetLatestChatLog request, PacketHeader header)
        {
            string error = TryGetChannelKey(context, request.ChannelType, parties, clans, resolveRegionKey,
                out string channelKey);
            if (error != null)
            {
                connection.Send(new ChatLogs { Logs = Array.Empty<Message_>() }, header.Seq);
                return;
            }

            Message_[] logs;
            lock (_gate)
            {
                if (!_history.TryGetValue(channelKey, out List<Message_> history))
                {
                    logs = Array.Empty<Message_>();
                }
                else
                {
                    int offset = request.Offset ?? 0;
                    int requestedLimit = request.Limit.HasValue ? request.Limit.Value : DefaultHistoryPageSize;
                    int limit = Math.Clamp(requestedLimit, 1, MaximumHistoryPerChannel);
                    int end = Math.Max(0, history.Count - offset);
                    int start = Math.Max(0, end - limit);
                    logs = history.Skip(start).Take(end - start).ToArray();
                }
            }
            connection.Send(new ChatLogs { Logs = logs }, header.Seq);
        });

        connection.Recv(delegate(SayInExclusiveChannel request, PacketHeader header)
        {
            string error = Publish(context, request, parties, clans, resolveRegionKey);
            if (error != null)
                connection.Send(new Abort { Text = error }, header.Seq);
        });
    }

    /// <summary>
    /// Drop chat history for dissolved parties. Party IDs are unique, so keeping their
    /// histories after the last member leaves only retains unreachable memory.
    /// </summary>
    public int PrunePartyHistory(PartyRegistry parties)
    {
        if (parties == null) return 0;

        var activeChannels = new HashSet<string>(
            parties.GetActivePartyIds().Select(id => "party:" + id), StringComparer.Ordinal);
        lock (_gate)
        {
            string[] staleChannels = _history.Keys
                .Where(key => key.StartsWith("party:", StringComparison.Ordinal) && !activeChannels.Contains(key))
                .ToArray();
            foreach (string channel in staleChannels) _history.Remove(channel);
            return staleChannels.Length;
        }
    }

    public void Remove(Connection connection)
    {
        if (connection == null) return;
        lock (_gate) _sessions.Remove(connection);
    }

    /// <summary>
    /// Accept a message from an authenticated gameplay player or Radiotower session.
    /// Returns null on success, otherwise a user-visible explanation.
    /// </summary>
    public string Publish(PlayerContext sender, SayInExclusiveChannel request,
        PartyRegistry parties, ClanRegistry clans, Func<PlayerContext, string> resolveRegionKey)
    {
        if (sender == null || string.IsNullOrWhiteSpace(sender.EntityId))
            return "Chat sender could not be identified.";

        string error = TryGetChannelKey(sender, request.ChannelType, parties, clans, resolveRegionKey,
            out string channelKey);
        if (error != null) return error;

        if (!TryNormalizeBody(request.Message.Body, out object body, out string bodyError))
            return bodyError;

        AppearPlayer appear = sender.AppearPlayer;
        Message_ normalized = new()
        {
            EntityId = sender.EntityId,
            Time = Times.UnixTimeNow(),
            Body = body,
            Speaker = new RadioId
            {
                Name = appear.Name ?? sender.PlayerInfo?.PlayerName ?? "Player",
                Freq = appear.Freq
            }
        };
        var outgoing = new SayInExclusiveChannel
        {
            Message = normalized,
            ChannelType = request.ChannelType
        };

        Session[] recipients;
        lock (_gate)
        {
            if (!_history.TryGetValue(channelKey, out List<Message_> history))
                _history[channelKey] = history = new List<Message_>();

            history.Add(normalized);
            if (history.Count > MaximumHistoryPerChannel)
                history.RemoveRange(0, history.Count - MaximumHistoryPerChannel);

            recipients = _sessions.Values
                .Where(session => session.Connection.Connected() &&
                    TryGetChannelKey(session.Context, request.ChannelType, parties, clans,
                        resolveRegionKey, out string recipientKey) == null &&
                    string.Equals(recipientKey, channelKey, StringComparison.Ordinal))
                .ToArray();
        }

        foreach (Session recipient in recipients)
            recipient.Connection.Send(outgoing);

        return null;
    }

    private static bool TryNormalizeBody(object body, out object normalized, out string error)
    {
        normalized = null;
        error = "Only plain text chat messages are supported by this server.";

        if (body is RadioTalk talk)
        {
            string value = (talk.Text ?? string.Empty).Trim();
            if (value.Length == 0) { error = "Chat message cannot be empty."; return false; }
            if (value.Length > MaximumMessageLength) { error = $"Chat message is limited to {MaximumMessageLength} characters."; return false; }
            normalized = new RadioTalk { Text = value };
            error = null;
            return true;
        }

        if (body is RadioDictation dictation)
        {
            string value = (dictation.Text ?? string.Empty).Trim();
            if (value.Length == 0) { error = "Chat message cannot be empty."; return false; }
            if (value.Length > MaximumMessageLength) { error = $"Chat message is limited to {MaximumMessageLength} characters."; return false; }
            normalized = new RadioDictation { Text = value };
            error = null;
            return true;
        }

        return false;
    }

    private static string TryGetChannelKey(PlayerContext context, ChannelType channelType,
        PartyRegistry parties, ClanRegistry clans, Func<PlayerContext, string> resolveRegionKey,
        out string channelKey)
    {
        channelKey = null;
        if (context == null || string.IsNullOrWhiteSpace(context.EntityId))
            return "Chat channel is unavailable for this character.";

        switch (channelType)
        {
            case ChannelType.Region:
            {
                string regionId = !string.IsNullOrWhiteSpace(context.RegionId)
                    ? context.RegionId
                    : resolveRegionKey?.Invoke(context);
                if (string.IsNullOrWhiteSpace(regionId)) regionId = "default";
                channelKey = "region:" + regionId;
                return null;
            }

            case ChannelType.Clan:
            {
                string clanId = context.AppearPlayer.Member.ClanId;
                ClanRecord clan = clans?.Find(clanId);
                if (clan == null || !clan.Members.ContainsKey(context.EntityId))
                    return "You must be a member of a clan to use clan chat.";
                channelKey = "clan:" + clan.Id;
                return null;
            }

            case ChannelType.Party:
            {
                PartyRegistry.Snapshot party = parties?.GetFor(context.EntityId)?.Party;
                if (party == null)
                    return "You must join a party to use party chat.";
                bool acceptedMember = string.Equals(party.LeaderEntityId, context.EntityId, StringComparison.Ordinal) ||
                    party.Members.Any(member => member.Accepted &&
                        string.Equals(member.EntityId, context.EntityId, StringComparison.Ordinal));
                if (!acceptedMember)
                    return "Accept the party invitation before using party chat.";
                channelKey = "party:" + party.Id;
                return null;
            }

            case ChannelType.PersonalRegions:
            {
                string regionId = context.RegionId ?? string.Empty;
                if (!regionId.StartsWith("personal_", StringComparison.OrdinalIgnoreCase))
                    return "Personal-region chat is only available while visiting a personal island.";
                channelKey = "personal-region:" + regionId;
                return null;
            }

            case ChannelType.System:
                return "System chat is read-only.";
            case ChannelType.Conversation:
                return "Private conversations are not available yet.";
            case ChannelType.ClanWar:
                return "Clan-war chat is not available yet.";
            default:
                return "Unknown chat channel.";
        }
    }
}
