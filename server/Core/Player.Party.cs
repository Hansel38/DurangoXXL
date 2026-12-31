using System;
using System.Collections.Generic;
using Durango.Network;
using Messages;
using UnityEngine;

namespace Durango.Online;

/// <summary>
/// Party protocol handlers and client snapshot construction.
/// Party membership is owned by the cluster's GameServer PartyRegistry; no player save is written.
/// </summary>
public partial class Player
{
    private void RegisterPartyHandlers()
    {
        _connection.Recv(delegate(GetParty msg, PacketHeader header)
        {
            SendCurrentPartyState();
        });

        _connection.Recv(delegate(MakeParty msg, PacketHeader header)
        {
            if (_partyRegistry == null)
            {
                Send(new Abort { Text = "Party service is unavailable." }, header.Seq);
                return;
            }
            ApplyPartyChange(_partyRegistry.Create(EntityId), header.Seq);
        });

        _connection.Recv(delegate(InviteIntoParty msg, PacketHeader header)
        {
            if (_partyRegistry == null)
            {
                Send(new Abort { Text = "Party service is unavailable." }, header.Seq);
                return;
            }
            bool inviteeOnline = _resolveOnlinePlayer?.Invoke(msg.InviteeEntityId) != null;
            ApplyPartyChange(_partyRegistry.Invite(EntityId, msg.InviteeEntityId, inviteeOnline), header.Seq);
        });

        _connection.Recv(delegate(JoinIntoParty msg, PacketHeader header)
        {
            if (_partyRegistry == null)
            {
                Send(new Abort { Text = "Party service is unavailable." }, header.Seq);
                return;
            }
            ApplyPartyChange(_partyRegistry.AcceptInvitation(EntityId), header.Seq);
        });

        _connection.Recv(delegate(RejectPartyInvitation msg, PacketHeader header)
        {
            if (_partyRegistry == null)
            {
                Send(new Abort { Text = "Party service is unavailable." }, header.Seq);
                return;
            }
            ApplyPartyChange(_partyRegistry.RejectOrCancelInvitation(EntityId, msg.InviteeEntityId), header.Seq);
        });

        _connection.Recv(delegate(LeaveParty msg, PacketHeader header)
        {
            if (_partyRegistry == null)
            {
                Send(new Abort { Text = "Party service is unavailable." }, header.Seq);
                return;
            }
            ApplyPartyChange(_partyRegistry.Leave(EntityId), header.Seq);
        });

        _connection.Recv(delegate(KickPartyMember msg, PacketHeader header)
        {
            if (_partyRegistry == null)
            {
                Send(new Abort { Text = "Party service is unavailable." }, header.Seq);
                return;
            }
            ApplyPartyChange(_partyRegistry.Kick(EntityId, msg.MemberEntityId), header.Seq);
        });

        _connection.Recv(delegate(ElectPartyLeader msg, PacketHeader header)
        {
            if (_partyRegistry == null)
            {
                Send(new Abort { Text = "Party service is unavailable." }, header.Seq);
                return;
            }
            ApplyPartyChange(_partyRegistry.TransferLeadership(EntityId, msg.MemberEntityId), header.Seq);
        });

        // Shared sailing routes require the separate party-route advertisement in port
        // interactions and are intentionally not enabled by Party v1.
        _connection.Recv(delegate(GetRoutesOfParty msg, PacketHeader header)
        {
            Send(new Routes
            {
                _Routes = null,
                ArchipelagoRoutes = Array.Empty<ArchipelagoRoute>()
            }, header.Seq);
        });
    }

    private void ApplyPartyChange(PartyRegistry.OperationResult result, uint seq)
    {
        if (result == null)
        {
            Send(new Abort { Text = "The party operation could not be completed." }, seq);
            return;
        }

        PublishPartyUpdates(result.AffectedEntityIds);
        if (!result.Success)
            Send(new Abort { Text = result.Error }, seq);
    }

    private void PublishPartyUpdates(IEnumerable<string> entityIds)
    {
        if (entityIds == null || _resolveOnlinePlayer == null) return;
        var sent = new HashSet<string>(StringComparer.Ordinal);
        foreach (string entityId in entityIds)
        {
            if (string.IsNullOrWhiteSpace(entityId) || !sent.Add(entityId)) continue;
            _resolveOnlinePlayer(entityId)?.SendCurrentPartyState();
        }
    }

    /// <summary>Push the authoritative current party snapshot, or the protocol's empty state.</summary>
    internal void SendCurrentPartyState()
    {
        if (_partyRegistry == null)
        {
            Send(new Messages.Party { Id = null, Info = null });
            return;
        }

        PartyRegistry.QueryResult query = _partyRegistry.GetFor(EntityId);
        Send(BuildPartyMessage(query.Party));
        // Querying also expires stale invitations; resynchronize all other affected online players.
        PublishPartyUpdates(query.AffectedEntityIds);
    }

    private Messages.Party BuildPartyMessage(PartyRegistry.Snapshot snapshot)
    {
        if (snapshot == null || _resolveOnlinePlayer == null)
            return new Messages.Party { Id = null, Info = null };

        Player leader = _resolveOnlinePlayer(snapshot.LeaderEntityId);
        if (leader == null)
            return new Messages.Party { Id = null, Info = null };

        var members = new List<Pair<PartierStatus, bool>>(snapshot.Members.Count);
        foreach (PartyRegistry.MemberSnapshot member in snapshot.Members)
        {
            Player onlineMember = _resolveOnlinePlayer(member.EntityId);
            // Membership is cleaned on disconnect. Skip only during the close callback's
            // short transition window rather than inventing an offline status payload.
            if (onlineMember == null) continue;
            members.Add(new Pair<PartierStatus, bool>(onlineMember.CreatePartierStatus(), member.Accepted));
        }

        AppearPlayer leaderAppear = leader._context.AppearPlayer;
        return new Messages.Party
        {
            Id = snapshot.Id,
            Info = new PartyInfo
            {
                LeaderRadioId = new RadioId
                {
                    Name = leaderAppear.Name ?? string.Empty,
                    Freq = leaderAppear.Freq
                },
                LeaderStatus = leader.CreatePartierStatus(),
                MemberStatus = members.ToArray()
            }
        };
    }

    /// <summary>Build status values from this online player's current context, not placeholder data.</summary>
    private PartierStatus CreatePartierStatus()
    {
        AppearPlayer appear = _context.AppearPlayer;
        Point2 tile = Point2.zero;
        Movement[] movements = appear.Move.Movements;
        if (movements != null)
        {
            for (int i = movements.Length - 1; i >= 0; i--)
            {
                Location[] path = movements[i].Path;
                if (path == null || path.Length == 0) continue;
                WorldPosition position = path[path.Length - 1].Position;
                // World positions use 200 world units per terrain tile (same conversion as
                // GameServer's entry-position construction).
                tile = new Point2(
                    Mathf.FloorToInt(position.x / 200f),
                    Mathf.FloorToInt(position.y / 200f));
                break;
            }
        }

        Dictionary<string, Gauge> gauges = appear.Survival.Gauges;
        Gauge health = gauges != null && gauges.TryGetValue(SurvivalState.KeyHealth, out Gauge healthGauge)
            ? healthGauge : null;
        Gauge energy = gauges != null && gauges.TryGetValue(SurvivalState.KeyEnergy, out Gauge energyGauge)
            ? energyGauge : null;

        return new PartierStatus
        {
            EntityId = EntityId,
            RegionId = _context.RegionId ?? string.Empty,
            Tile = tile,
            Health = GaugePair(health),
            Energy = GaugePair(energy),
            Level = appear.Level,
            IsOnline = true,
            ExpiresAt = 0.0
        };
    }

    private static Vector2 GaugePair(Gauge gauge)
    {
        return gauge == null ? Vector2.zero : new Vector2(gauge.Get(), gauge.Max());
    }
}
