using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Durango.Utils;
using Messages;
using Newtonsoft.Json;
using Shared.Player;

namespace Durango.Online;

/// <summary>
/// Persistent, cluster-wide friend relationships. Character saves are not modified.
/// The registry lives beside clans.json and is shared by every loaded island.
/// </summary>
public sealed class SocialRegistry
{
    private readonly object _gate = new();

    [JsonProperty("version")]
    public int Version = 1;

    [JsonProperty("profiles")]
    public Dictionary<string, SocialProfile> Profiles = new(StringComparer.Ordinal);

    [JsonIgnore]
    private string _path;

    public sealed class OperationResult
    {
        public bool Success { get; }
        public string Error { get; }
        public IReadOnlyList<string> AffectedEntityIds { get; }
        public string OtherEntityId { get; }

        internal OperationResult(bool success, string error, IEnumerable<string> affected, string otherEntityId = null)
        {
            Success = success;
            Error = error ?? string.Empty;
            AffectedEntityIds = affected?.Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal).ToArray() ?? Array.Empty<string>();
            OtherEntityId = otherEntityId;
        }
    }

    public sealed class SocialProfile
    {
        [JsonProperty("friends")]
        public Dictionary<string, int> Friends = new(StringComparer.Ordinal);

        [JsonProperty("sent_requests")]
        public List<string> SentRequests = new();

        [JsonProperty("received_requests")]
        public List<string> ReceivedRequests = new();

        public void Normalize()
        {
            Friends ??= new Dictionary<string, int>(StringComparer.Ordinal);
            SentRequests ??= new List<string>();
            ReceivedRequests ??= new List<string>();

            foreach (string key in Friends.Keys.ToArray())
            {
                if (string.IsNullOrWhiteSpace(key) || !Enum.IsDefined(typeof(Shared.Player.FriendType), Friends[key]))
                    Friends.Remove(key);
            }

            NormalizeList(SentRequests);
            NormalizeList(ReceivedRequests);
        }

        private static void NormalizeList(List<string> values)
        {
            for (int i = values.Count - 1; i >= 0; i--)
            {
                if (string.IsNullOrWhiteSpace(values[i])) values.RemoveAt(i);
            }
            var unique = values.Distinct(StringComparer.Ordinal).ToArray();
            values.Clear();
            values.AddRange(unique);
        }

        internal SocialProfile Clone() => new()
        {
            Friends = new Dictionary<string, int>(Friends ?? new(), StringComparer.Ordinal),
            SentRequests = new List<string>(SentRequests ?? new()),
            ReceivedRequests = new List<string>(ReceivedRequests ?? new())
        };
    }

    public static SocialRegistry Load(string path)
    {
        bool hasExistingFile = File.Exists(path) || File.Exists(path + ".bak");
        SocialRegistry registry = SafeSave.ReadWithBackup(
            path, "social-registry", bytes => Json.Read<SocialRegistry>(bytes));

        if (registry == null && hasExistingFile)
        {
            throw new InvalidDataException(
                "Social registry and its backup exist but cannot be read. Preserve the files and repair them before starting the server.");
        }

        registry ??= new SocialRegistry();
        registry._path = path;
        registry.Normalize();
        return registry;
    }

    public bool Save()
    {
        lock (_gate) return SaveLocked();
    }

    private bool SaveLocked()
    {
        if (string.IsNullOrEmpty(_path)) return true;
        return SafeSave.WriteAtomic(_path, Json.WriteToBytes(this), "social-registry");
    }

    public void Normalize()
    {
        lock (_gate)
        {
            Profiles ??= new Dictionary<string, SocialProfile>(StringComparer.Ordinal);
            foreach (string entityId in Profiles.Keys.ToArray())
            {
                SocialProfile profile = Profiles[entityId];
                if (string.IsNullOrWhiteSpace(entityId) || profile == null)
                {
                    Profiles.Remove(entityId);
                    continue;
                }
                profile.Normalize();
                profile.SentRequests.RemoveAll(id => id == entityId || profile.Friends.ContainsKey(id));
                profile.ReceivedRequests.RemoveAll(id => id == entityId || profile.Friends.ContainsKey(id));
            }

            // Accepted friendships are reciprocal. Repair a partial write using the
            // profile that already contains the relationship, never inventing new links.
            foreach (var pair in Profiles.ToArray())
            {
                foreach (var friend in pair.Value.Friends.ToArray())
                {
                    SocialProfile other = GetOrCreate(friend.Key);
                    if (!other.Friends.ContainsKey(pair.Key))
                        other.Friends[pair.Key] = friend.Value;
                    other.SentRequests.Remove(pair.Key);
                    other.ReceivedRequests.Remove(pair.Key);
                    pair.Value.SentRequests.Remove(friend.Key);
                    pair.Value.ReceivedRequests.Remove(friend.Key);
                }
            }
        }
    }

    public Social GetSocial(string entityId)
    {
        lock (_gate)
        {
            SocialProfile profile = FindOrEmpty(entityId);
            var friends = new Dictionary<string, Shared.Player.FriendType>(StringComparer.Ordinal);
            foreach (var pair in profile.Friends.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                friends[pair.Key] = (Shared.Player.FriendType)pair.Value;

            return new Social
            {
                FollowingEntityIds = Array.Empty<string>(),
                FriendEntities = friends,
                ReceivedFriendRequests = profile.ReceivedRequests.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
                SentFriendRequests = profile.SentRequests.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
                BlockedEntityIds = Array.Empty<string>(),
                FavoriteRegionOwners = Array.Empty<string>()
            };
        }
    }

    public Shared.Player.FriendType GetShared.Player.FriendType(string entityId, string friendEntityId)
    {
        lock (_gate)
        {
            SocialProfile profile = FindOrEmpty(entityId);
            return profile.Friends.TryGetValue(friendEntityId ?? string.Empty, out int value)
                ? (Shared.Player.FriendType)value
                : Shared.Player.FriendType.Invalid;
        }
    }

    public OperationResult RequestFriend(string actorEntityId, string targetEntityId, bool targetExists)
    {
        lock (_gate)
        {
            if (!ValidPair(actorEntityId, targetEntityId))
                return Failure("Select a valid character.", actorEntityId, targetEntityId);
            if (!targetExists)
                return Failure("That character could not be found.", actorEntityId, targetEntityId);

            SocialProfile actor = FindOrEmpty(actorEntityId);
            if (actor.Friends.ContainsKey(targetEntityId))
                return Success(actorEntityId, targetEntityId);

            SocialProfile target = FindOrEmpty(targetEntityId);
            if (target.Friends.ContainsKey(actorEntityId))
                return Success(actorEntityId, targetEntityId);
            if (actor.ReceivedRequests.Contains(targetEntityId))
                return Failure("That character has already sent you a friend request. Accept it first.", actorEntityId, targetEntityId);
            if (actor.SentRequests.Contains(targetEntityId))
                return Success(actorEntityId, targetEntityId);

            return Mutate(new[] { actorEntityId, targetEntityId }, () =>
            {
                GetOrCreate(actorEntityId).SentRequests.Add(targetEntityId);
                GetOrCreate(targetEntityId).ReceivedRequests.Add(actorEntityId);
            }, actorEntityId, targetEntityId);
        }
    }

    public OperationResult AcceptFriendRequest(string actorEntityId, string requesterEntityId)
    {
        lock (_gate)
        {
            if (!ValidPair(actorEntityId, requesterEntityId))
                return Failure("Select a valid friend request.", actorEntityId, requesterEntityId);

            SocialProfile actor = FindOrEmpty(actorEntityId);
            SocialProfile requester = FindOrEmpty(requesterEntityId);
            if (!actor.ReceivedRequests.Contains(requesterEntityId) ||
                !requester.SentRequests.Contains(actorEntityId))
                return Failure("That friend request is no longer available.", actorEntityId, requesterEntityId);

            if (actor.Friends.Count >= 200 || requester.Friends.Count >= 200)
                return Failure("The friend list is full.", actorEntityId, requesterEntityId);

            return Mutate(new[] { actorEntityId, requesterEntityId }, () =>
            {
                SocialProfile accepted = GetOrCreate(actorEntityId);
                SocialProfile sender = GetOrCreate(requesterEntityId);
                accepted.ReceivedRequests.Remove(requesterEntityId);
                sender.SentRequests.Remove(actorEntityId);
                accepted.Friends[requesterEntityId] = (int)Shared.Player.FriendType.JustFriend;
                sender.Friends[actorEntityId] = (int)Shared.Player.FriendType.JustFriend;
            }, actorEntityId, requesterEntityId);
        }
    }

    public OperationResult RefuseFriendRequest(string actorEntityId, string requesterEntityId)
    {
        lock (_gate)
        {
            if (!ValidPair(actorEntityId, requesterEntityId))
                return Failure("Select a valid friend request.", actorEntityId, requesterEntityId);
            SocialProfile actor = FindOrEmpty(actorEntityId);
            SocialProfile requester = FindOrEmpty(requesterEntityId);
            if (!actor.ReceivedRequests.Contains(requesterEntityId) ||
                !requester.SentRequests.Contains(actorEntityId))
                return Failure("That friend request is no longer available.", actorEntityId, requesterEntityId);

            return Mutate(new[] { actorEntityId, requesterEntityId }, () =>
            {
                GetOrCreate(actorEntityId).ReceivedRequests.Remove(requesterEntityId);
                GetOrCreate(requesterEntityId).SentRequests.Remove(actorEntityId);
            }, actorEntityId, requesterEntityId);
        }
    }

    public OperationResult CancelFriendRequest(string actorEntityId, string targetEntityId)
    {
        lock (_gate)
        {
            if (!ValidPair(actorEntityId, targetEntityId))
                return Failure("Select a valid pending friend request.", actorEntityId, targetEntityId);
            SocialProfile actor = FindOrEmpty(actorEntityId);
            SocialProfile target = FindOrEmpty(targetEntityId);
            if (!actor.SentRequests.Contains(targetEntityId) ||
                !target.ReceivedRequests.Contains(actorEntityId))
                return Failure("That friend request is no longer pending.", actorEntityId, targetEntityId);

            return Mutate(new[] { actorEntityId, targetEntityId }, () =>
            {
                GetOrCreate(actorEntityId).SentRequests.Remove(targetEntityId);
                GetOrCreate(targetEntityId).ReceivedRequests.Remove(actorEntityId);
            }, actorEntityId, targetEntityId);
        }
    }

    public OperationResult RemoveFriend(string actorEntityId, string targetEntityId)
    {
        lock (_gate)
        {
            if (!ValidPair(actorEntityId, targetEntityId))
                return Failure("Select a valid friend.", actorEntityId, targetEntityId);
            if (!FindOrEmpty(actorEntityId).Friends.ContainsKey(targetEntityId))
                return Failure("That character is not on your friend list.", actorEntityId, targetEntityId);

            return Mutate(new[] { actorEntityId, targetEntityId }, () =>
            {
                GetOrCreate(actorEntityId).Friends.Remove(targetEntityId);
                GetOrCreate(targetEntityId).Friends.Remove(actorEntityId);
            }, actorEntityId, targetEntityId);
        }
    }

    public OperationResult SetShared.Player.FriendType(string actorEntityId, string friendEntityId, Shared.Player.FriendType type)
    {
        lock (_gate)
        {
            if (!ValidPair(actorEntityId, friendEntityId) ||
                (type != Shared.Player.FriendType.JustFriend && type != Shared.Player.FriendType.BestFriend))
                return Failure("Select a valid friend type.", actorEntityId, friendEntityId);
            if (!FindOrEmpty(actorEntityId).Friends.ContainsKey(friendEntityId))
                return Failure("That character is not on your friend list.", actorEntityId, friendEntityId);

            return Mutate(new[] { actorEntityId }, () =>
            {
                GetOrCreate(actorEntityId).Friends[friendEntityId] = (int)type;
            }, actorEntityId, friendEntityId);
        }
    }

    private OperationResult Mutate(IEnumerable<string> entityIds, Action mutation,
        string actorEntityId, string otherEntityId)
    {
        var backups = new Dictionary<string, SocialProfile>(StringComparer.Ordinal);
        foreach (string entityId in entityIds.Distinct(StringComparer.Ordinal))
            backups[entityId] = Profiles.TryGetValue(entityId, out SocialProfile profile) ? profile.Clone() : null;

        mutation();
        if (SaveLocked())
            return Success(actorEntityId, otherEntityId);

        foreach (var pair in backups)
        {
            if (pair.Value == null) Profiles.Remove(pair.Key);
            else Profiles[pair.Key] = pair.Value;
        }
        return Failure("Social data could not be saved. The operation was not applied.", actorEntityId, otherEntityId);
    }

    private SocialProfile FindOrEmpty(string entityId) =>
        !string.IsNullOrWhiteSpace(entityId) && Profiles.TryGetValue(entityId, out SocialProfile profile)
            ? profile
            : EmptyProfile;

    private static readonly SocialProfile EmptyProfile = new();

    private SocialProfile GetOrCreate(string entityId)
    {
        if (!Profiles.TryGetValue(entityId, out SocialProfile profile))
            Profiles[entityId] = profile = new SocialProfile();
        return profile;
    }

    private static bool ValidPair(string actor, string target) =>
        !string.IsNullOrWhiteSpace(actor) && !string.IsNullOrWhiteSpace(target) &&
        !string.Equals(actor, target, StringComparison.Ordinal);

    private static OperationResult Success(string actor, string other) =>
        new(true, null, new[] { actor, other }, other);

    private static OperationResult Failure(string error, string actor, string other) =>
        new(false, error, Array.Empty<string>(), other);
}
