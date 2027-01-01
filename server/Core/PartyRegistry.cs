using System;
using System.Collections.Generic;
using System.Linq;

namespace Durango.Online;

/// <summary>
/// Cluster-wide, in-memory party state. Character saves are deliberately not modified.
/// A party exists only while at least one accepted member remains online.
/// </summary>
public sealed class PartyRegistry
{
    public const int MaximumMembers = 5;
    public const double InvitationLifetimeSeconds = 300.0;

    private readonly object _gate = new();
    private readonly Func<double> _clock;
    private readonly Dictionary<string, PartyRecord> _parties = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _partyByMember = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _partyByInvitee = new(StringComparer.Ordinal);

    public PartyRegistry(Func<double> clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
    }

    public sealed class MemberSnapshot
    {
        public string EntityId { get; }
        public bool Accepted { get; }

        internal MemberSnapshot(string entityId, bool accepted)
        {
            EntityId = entityId;
            Accepted = accepted;
        }
    }

    public sealed class Snapshot
    {
        public string Id { get; }
        public string LeaderEntityId { get; }
        public IReadOnlyList<MemberSnapshot> Members { get; }

        internal Snapshot(PartyRecord party)
        {
            Id = party.Id;
            LeaderEntityId = party.LeaderEntityId;
            Members = party.Members
                .Select(member => new MemberSnapshot(member.EntityId, member.Accepted))
                .ToArray();
        }
    }

    public sealed class OperationResult
    {
        public bool Success { get; }
        public string Error { get; }
        public IReadOnlyList<string> AffectedEntityIds { get; }

        internal OperationResult(bool success, string error, IEnumerable<string> affected)
        {
            Success = success;
            Error = error ?? string.Empty;
            AffectedEntityIds = Distinct(affected);
        }
    }

    public sealed class QueryResult
    {
        public Snapshot Party { get; }
        public IReadOnlyList<string> AffectedEntityIds { get; }

        internal QueryResult(Snapshot party, IEnumerable<string> affected)
        {
            Party = party;
            AffectedEntityIds = Distinct(affected);
        }
    }

    internal sealed class PartyRecord
    {
        public string Id;
        public string LeaderEntityId;
        public readonly List<MemberRecord> Members = new();
    }

    internal sealed class MemberRecord
    {
        public string EntityId;
        public bool Accepted;
        public double InvitationExpiresAt;
    }

    public OperationResult Create(string leaderEntityId)
    {
        lock (_gate)
        {
            var affected = ExpireInvitationsLocked(_clock());
            if (string.IsNullOrWhiteSpace(leaderEntityId))
                return Result(false, "A valid character is required to create a party.", affected);
            if (_partyByMember.ContainsKey(leaderEntityId) || _partyByInvitee.ContainsKey(leaderEntityId))
                return Result(false, "This character already belongs to a party or has a pending invitation.", affected);

            var party = new PartyRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                LeaderEntityId = leaderEntityId
            };
            _parties.Add(party.Id, party);
            _partyByMember.Add(leaderEntityId, party.Id);
            affected.Add(leaderEntityId);
            return Result(true, null, affected);
        }
    }

    public OperationResult Invite(string leaderEntityId, string inviteeEntityId, bool inviteeIsOnline)
    {
        lock (_gate)
        {
            var affected = ExpireInvitationsLocked(_clock());
            if (string.IsNullOrWhiteSpace(leaderEntityId) || string.IsNullOrWhiteSpace(inviteeEntityId))
                return Result(false, "A valid online character must be selected.", affected);
            if (string.Equals(leaderEntityId, inviteeEntityId, StringComparison.Ordinal))
                return Result(false, "You cannot invite yourself.", affected);
            if (!inviteeIsOnline)
                return Result(false, "The selected character is not online.", affected);
            if (_partyByMember.ContainsKey(inviteeEntityId) || _partyByInvitee.ContainsKey(inviteeEntityId))
                return Result(false, "That character already belongs to a party or has a pending invitation.", affected);
            if (_partyByInvitee.ContainsKey(leaderEntityId))
                return Result(false, "Accept or reject your pending party invitation before inviting someone else.", affected);

            // The client enables InviteIntoParty while solo (PartySystem.NotInParty).
            // Match that contract by creating the leader's party on the first invite.
            if (!_partyByMember.TryGetValue(leaderEntityId, out string partyId) ||
                !_parties.TryGetValue(partyId, out PartyRecord party))
            {
                party = new PartyRecord
                {
                    Id = Guid.NewGuid().ToString("N"),
                    LeaderEntityId = leaderEntityId
                };
                _parties.Add(party.Id, party);
                _partyByMember.Add(leaderEntityId, party.Id);
                affected.Add(leaderEntityId);
            }
            if (!string.Equals(party.LeaderEntityId, leaderEntityId, StringComparison.Ordinal))
                return Result(false, "Only the party leader can send invitations.", affected);
            if (1 + party.Members.Count >= MaximumMembers)
                return Result(false, "The party is full.", affected);

            party.Members.Add(new MemberRecord
            {
                EntityId = inviteeEntityId,
                Accepted = false,
                InvitationExpiresAt = _clock() + InvitationLifetimeSeconds
            });
            _partyByInvitee.Add(inviteeEntityId, party.Id);
            TouchParty(party, affected);
            affected.Add(inviteeEntityId);
            return Result(true, null, affected);
        }
    }

    public OperationResult AcceptInvitation(string inviteeEntityId)
    {
        lock (_gate)
        {
            var affected = ExpireInvitationsLocked(_clock());
            if (string.IsNullOrWhiteSpace(inviteeEntityId) ||
                !_partyByInvitee.TryGetValue(inviteeEntityId, out string partyId) ||
                !_parties.TryGetValue(partyId, out PartyRecord party))
                return Result(false, "There is no active party invitation for this character.", affected);

            MemberRecord invitation = party.Members.Find(member =>
                !member.Accepted && string.Equals(member.EntityId, inviteeEntityId, StringComparison.Ordinal));
            if (invitation == null || invitation.InvitationExpiresAt <= _clock())
            {
                RemoveInvitationLocked(party, inviteeEntityId);
                TouchParty(party, affected);
                affected.Add(inviteeEntityId);
                return Result(false, "The party invitation has expired.", affected);
            }
            if (_partyByMember.ContainsKey(inviteeEntityId))
                return Result(false, "This character already belongs to a party.", affected);
            if (1 + party.Members.Count > MaximumMembers)
                return Result(false, "The party is full.", affected);

            invitation.Accepted = true;
            invitation.InvitationExpiresAt = 0.0;
            _partyByInvitee.Remove(inviteeEntityId);
            _partyByMember.Add(inviteeEntityId, party.Id);
            TouchParty(party, affected);
            return Result(true, null, affected);
        }
    }

    /// <summary>
    /// A null/empty invitee means the caller rejects their own invitation.
    /// A non-empty invitee means the leader cancels that pending invitation.
    /// </summary>
    public OperationResult RejectOrCancelInvitation(string actorEntityId, string inviteeEntityId)
    {
        lock (_gate)
        {
            var affected = ExpireInvitationsLocked(_clock());
            string targetEntityId = string.IsNullOrEmpty(inviteeEntityId) ? actorEntityId : inviteeEntityId;
            if (string.IsNullOrWhiteSpace(actorEntityId) || string.IsNullOrWhiteSpace(targetEntityId) ||
                !_partyByInvitee.TryGetValue(targetEntityId, out string partyId) ||
                !_parties.TryGetValue(partyId, out PartyRecord party))
                return Result(false, "There is no active party invitation to reject or cancel.", affected);

            if (!string.IsNullOrEmpty(inviteeEntityId) &&
                !string.Equals(party.LeaderEntityId, actorEntityId, StringComparison.Ordinal))
                return Result(false, "Only the party leader can cancel another character's invitation.", affected);
            if (string.IsNullOrEmpty(inviteeEntityId) &&
                !string.Equals(actorEntityId, targetEntityId, StringComparison.Ordinal))
                return Result(false, "Only the invited character can reject this invitation.", affected);

            RemoveInvitationLocked(party, targetEntityId);
            TouchParty(party, affected);
            affected.Add(targetEntityId);
            return Result(true, null, affected);
        }
    }

    public OperationResult Leave(string entityId)
    {
        lock (_gate)
        {
            var affected = ExpireInvitationsLocked(_clock());
            if (!RemoveMemberLocked(entityId, affected, out string error))
                return Result(false, error, affected);
            return Result(true, null, affected);
        }
    }

    public OperationResult Kick(string leaderEntityId, string targetEntityId)
    {
        lock (_gate)
        {
            var affected = ExpireInvitationsLocked(_clock());
            if (string.IsNullOrWhiteSpace(leaderEntityId) || string.IsNullOrWhiteSpace(targetEntityId) ||
                !_partyByMember.TryGetValue(leaderEntityId, out string partyId) ||
                !_parties.TryGetValue(partyId, out PartyRecord party))
                return Result(false, "You are not the leader of a party.", affected);
            if (!string.Equals(party.LeaderEntityId, leaderEntityId, StringComparison.Ordinal))
                return Result(false, "Only the party leader can remove a member.", affected);
            if (string.Equals(leaderEntityId, targetEntityId, StringComparison.Ordinal))
                return Result(false, "The party leader cannot remove themselves; use Leave Party.", affected);

            MemberRecord target = party.Members.Find(member =>
                string.Equals(member.EntityId, targetEntityId, StringComparison.Ordinal));
            if (target == null)
                return Result(false, "That character is not a member or invitee of this party.", affected);

            if (target.Accepted) _partyByMember.Remove(targetEntityId);
            else _partyByInvitee.Remove(targetEntityId);
            party.Members.Remove(target);
            TouchParty(party, affected);
            affected.Add(targetEntityId);
            return Result(true, null, affected);
        }
    }

    public OperationResult TransferLeadership(string leaderEntityId, string targetEntityId)
    {
        lock (_gate)
        {
            var affected = ExpireInvitationsLocked(_clock());
            if (string.IsNullOrWhiteSpace(leaderEntityId) || string.IsNullOrWhiteSpace(targetEntityId) ||
                !_partyByMember.TryGetValue(leaderEntityId, out string partyId) ||
                !_parties.TryGetValue(partyId, out PartyRecord party))
                return Result(false, "You are not the leader of a party.", affected);
            if (!string.Equals(party.LeaderEntityId, leaderEntityId, StringComparison.Ordinal))
                return Result(false, "Only the party leader can transfer leadership.", affected);

            MemberRecord target = party.Members.Find(member =>
                member.Accepted && string.Equals(member.EntityId, targetEntityId, StringComparison.Ordinal));
            if (target == null)
                return Result(false, "Leadership can only be transferred to an accepted party member.", affected);

            string oldLeader = party.LeaderEntityId;
            party.Members.Remove(target);
            party.Members.Add(new MemberRecord { EntityId = oldLeader, Accepted = true });
            party.LeaderEntityId = targetEntityId;
            TouchParty(party, affected);
            return Result(true, null, affected);
        }
    }

    /// <summary>Remove an entity when its gameplay connection closes. Parties are not persisted.</summary>
    public OperationResult RemoveDisconnected(string entityId)
    {
        lock (_gate)
        {
            var affected = ExpireInvitationsLocked(_clock());
            if (_partyByInvitee.TryGetValue(entityId ?? string.Empty, out string invitePartyId) &&
                _parties.TryGetValue(invitePartyId, out PartyRecord inviteParty))
            {
                RemoveInvitationLocked(inviteParty, entityId);
                TouchParty(inviteParty, affected);
                affected.Add(entityId);
            }

            if (_partyByMember.ContainsKey(entityId ?? string.Empty))
                RemoveMemberLocked(entityId, affected, out _);

            return Result(true, null, affected);
        }
    }

    /// <summary>Return a stable snapshot of active party IDs for dependent services.</summary>
    public IReadOnlyList<string> GetActivePartyIds()
    {
        lock (_gate) return _parties.Keys.ToArray();
    }

    public OperationResult ExpireInvitations()
    {
        lock (_gate)
        {
            return Result(true, null, ExpireInvitationsLocked(_clock()));
        }
    }

    public QueryResult GetFor(string entityId)
    {
        lock (_gate)
        {
            var affected = ExpireInvitationsLocked(_clock());
            string partyId = null;
            if (!string.IsNullOrWhiteSpace(entityId))
            {
                if (!_partyByMember.TryGetValue(entityId, out partyId))
                    _partyByInvitee.TryGetValue(entityId, out partyId);
            }
            Snapshot snapshot = partyId != null && _parties.TryGetValue(partyId, out PartyRecord party)
                ? new Snapshot(party)
                : null;
            return new QueryResult(snapshot, affected);
        }
    }

    private bool RemoveMemberLocked(string entityId, HashSet<string> affected, out string error)
    {
        error = "This character is not a member of a party.";
        if (string.IsNullOrWhiteSpace(entityId) ||
            !_partyByMember.TryGetValue(entityId, out string partyId) ||
            !_parties.TryGetValue(partyId, out PartyRecord party))
            return false;

        _partyByMember.Remove(entityId);
        if (!string.Equals(party.LeaderEntityId, entityId, StringComparison.Ordinal))
        {
            party.Members.RemoveAll(member =>
                member.Accepted && string.Equals(member.EntityId, entityId, StringComparison.Ordinal));
            TouchParty(party, affected);
            affected.Add(entityId);
            error = null;
            return true;
        }

        // The oldest accepted online member becomes leader. Pending invitees are never promoted.
        MemberRecord successor = party.Members.Find(member => member.Accepted);
        if (successor != null)
        {
            party.Members.Remove(successor);
            party.LeaderEntityId = successor.EntityId;
            TouchParty(party, affected);
            affected.Add(entityId);
            error = null;
            return true;
        }

        // No accepted member remains. Dissolve the party and clear every pending invitation.
        foreach (MemberRecord member in party.Members)
        {
            _partyByInvitee.Remove(member.EntityId);
            affected.Add(member.EntityId);
        }
        affected.Add(entityId);
        _parties.Remove(party.Id);
        error = null;
        return true;
    }

    private void RemoveInvitationLocked(PartyRecord party, string inviteeEntityId)
    {
        party.Members.RemoveAll(member =>
            !member.Accepted && string.Equals(member.EntityId, inviteeEntityId, StringComparison.Ordinal));
        _partyByInvitee.Remove(inviteeEntityId);
    }

    private HashSet<string> ExpireInvitationsLocked(double now)
    {
        var affected = new HashSet<string>(StringComparer.Ordinal);
        foreach (PartyRecord party in _parties.Values)
        {
            List<string> expired = party.Members
                .Where(member => !member.Accepted && member.InvitationExpiresAt <= now)
                .Select(member => member.EntityId)
                .ToList();
            if (expired.Count == 0) continue;

            foreach (string entityId in expired)
            {
                RemoveInvitationLocked(party, entityId);
                affected.Add(entityId);
            }
            TouchParty(party, affected);
        }
        return affected;
    }

    private static void TouchParty(PartyRecord party, HashSet<string> affected)
    {
        affected.Add(party.LeaderEntityId);
        foreach (MemberRecord member in party.Members) affected.Add(member.EntityId);
    }

    private static OperationResult Result(bool success, string error, HashSet<string> affected) =>
        new(success, error, affected);

    private static IReadOnlyList<string> Distinct(IEnumerable<string> values) =>
        values?.Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal).ToArray() ?? Array.Empty<string>();
}
