using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Durango.Utils;
using Messages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Durango.Online;

/// <summary>
/// Cluster-wide clan data. Clan data is not world data: players can move between
/// islands, so one registry is shared by the Gateway and every gameplay connection.
/// </summary>
public sealed class ClanRegistry
{
    // Server policy, not a value recovered from the client assets.
    public const int DefaultCapacity = 20;

    [JsonProperty("version")]
    public int Version = 1;

    [JsonProperty("clans")]
    public Dictionary<string, ClanRecord> Clans = new(StringComparer.Ordinal);

    [JsonIgnore]
    private string _path;

    public static ClanRegistry Load(string path)
    {
        bool hasExistingFile = File.Exists(path) || File.Exists(path + ".bak");
        ClanRegistry registry = SafeSave.ReadWithBackup(
            path, "clan-registry", bytes => Json.Read<ClanRegistry>(bytes));

        // Do not silently replace an existing but unreadable registry with an empty one.
        if (registry == null && hasExistingFile)
        {
            throw new InvalidDataException(
                "Clan registry and its backup exist but cannot be read. Preserve the files and repair them before starting the server.");
        }

        registry ??= new ClanRegistry();
        registry._path = path;
        registry.Normalize();
        return registry;
    }

    public bool Save()
    {
        return SafeSave.WriteAtomic(_path, Json.WriteToBytes(this), "clan-registry");
    }

    public void Normalize()
    {
        Clans ??= new Dictionary<string, ClanRecord>(StringComparer.Ordinal);

        foreach (KeyValuePair<string, ClanRecord> pair in Clans.ToArray())
        {
            if (pair.Value == null)
            {
                Clans.Remove(pair.Key);
                continue;
            }

            pair.Value.Id = string.IsNullOrEmpty(pair.Value.Id) ? pair.Key : pair.Value.Id;
            pair.Value.Normalize();
        }
    }

    public ClanRecord Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || Clans == null) return null;
        return Clans.TryGetValue(id, out ClanRecord clan) ? clan : null;
    }

    public ClanRecord FindByName(string name, string exceptId = null)
    {
        if (string.IsNullOrWhiteSpace(name) || Clans == null) return null;
        return Clans.Values.FirstOrDefault(clan =>
            clan != null &&
            !string.Equals(clan.Id, exceptId, StringComparison.Ordinal) &&
            string.Equals(clan.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public IEnumerable<ClanRecord> Search(string keyword)
    {
        IEnumerable<ClanRecord> query = (Clans?.Values ?? Enumerable.Empty<ClanRecord>())
            .Where(clan => clan != null);

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            string term = keyword.Trim();
            query = query.Where(clan =>
                (clan.Name ?? string.Empty).IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        return query
            .OrderByDescending(clan => clan.Members?.Count ?? 0)
            .ThenBy(clan => clan.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(clan => clan.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public ClanRecord Create(string name, string founderEntityId, string mainland = "")
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Clan name is required.", nameof(name));
        if (string.IsNullOrWhiteSpace(founderEntityId)) throw new ArgumentException("Founder entity id is required.", nameof(founderEntityId));
        if (FindByName(name) != null) throw new InvalidOperationException("A clan with this name already exists.");

        var clan = new ClanRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name.Trim(),
            Mainland = mainland ?? string.Empty,
            Level = 1,
            Exp = 0f,
            Fund = 0f,
            Capacity = DefaultCapacity,
            Members = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [founderEntityId] = ClanRecord.LeaderRoleId
            },
            Appliers = new List<string>(),
            RoleInfos = ClanRecord.CreateDefaultRoles()
        };

        Clans.Add(clan.Id, clan);
        return clan;
    }

    public bool Remove(string id)
    {
        return !string.IsNullOrWhiteSpace(id) && Clans.Remove(id);
    }

    /// <summary>
    /// Rebuild the cached Member fields in player saves from this cluster-wide registry.
    /// The registry is authoritative so a crash between a clan save and a player save
    /// cannot leave a character advertising a clan that no longer contains it.
    /// </summary>
    public void Reconcile(IEnumerable<PlayerContext> playerContexts)
    {
        if (playerContexts == null) return;

        var contexts = playerContexts
            .Where(context => context != null && !string.IsNullOrEmpty(context.EntityId))
            .GroupBy(context => context.EntityId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var memberships = new Dictionary<string, (ClanRecord Clan, int RoleId)>(StringComparer.Ordinal);
        var applications = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ClanRecord clan in Clans.Values.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            foreach (KeyValuePair<string, int> member in clan.Members)
            {
                if (!memberships.TryAdd(member.Key, (clan, member.Value)))
                {
                    Console.WriteLine($"[clan] duplicate membership for {member.Key}; keeping the first registry entry");
                }
            }
            foreach (string applicant in clan.Appliers)
            {
                if (!string.IsNullOrWhiteSpace(applicant) && !memberships.ContainsKey(applicant))
                    applications.TryAdd(applicant, clan.Id);
            }
        }

        foreach (KeyValuePair<string, PlayerContext> pair in contexts)
        {
            PlayerContext context = pair.Value;
            AppearPlayer appear = context.AppearPlayer;
            Member member = appear.Member;
            string clanId = string.Empty;
            string clanName = string.Empty;
            string applyingClanId = string.Empty;
            int roleId = -1;

            if (memberships.TryGetValue(pair.Key, out var membership))
            {
                clanId = membership.Clan.Id;
                clanName = membership.Clan.Name;
                roleId = membership.RoleId;
            }
            else if (applications.TryGetValue(pair.Key, out string applicationId))
            {
                applyingClanId = applicationId;
            }

            bool changed = member.EntityId != pair.Key ||
                           member.ClanId != clanId ||
                           member.ClanName != clanName ||
                           member.RoleId != roleId ||
                           member.ApplyingClanId != applyingClanId;
            if (!changed) continue;

            member.EntityId = pair.Key;
            member.ClanId = clanId;
            member.ClanName = clanName;
            member.RoleId = roleId;
            member.ApplyingClanId = applyingClanId;
            appear.Member = member;
            context.AppearPlayer = appear;
            try
            {
                context.Save();
            }
            catch (Exception e)
            {
                Console.WriteLine($"[clan] failed to reconcile player {pair.Key}: {e.Message}");
            }
        }
    }
}

/// <summary>Persistent representation of one clan, plus the exact client HTTP DTO projection.</summary>
public sealed class ClanRecord
{
    public const int MemberRoleId = 0;
    public const int OfficerRoleId = 1;
    public const int LeaderRoleId = 2;

    public const int PermissionApproveMember = 1;
    public const int PermissionPromoteMember = 2;
    public const int PermissionEditClanInfo = 4;
    public const int PermissionOccupyWarphole = 8;
    public const int PermissionResearch = 16;

    [JsonProperty("id")] public string Id;
    [JsonProperty("name")] public string Name;
    [JsonProperty("fund")] public float Fund;
    [JsonProperty("level")] public int Level = 1;
    [JsonProperty("exp")] public float Exp;
    [JsonProperty("intro")] public string Intro = string.Empty;
    [JsonProperty("notice")] public string Notice = string.Empty;
    [JsonProperty("capacity")] public int Capacity = ClanRegistry.DefaultCapacity;
    [JsonProperty("mainland")] public string Mainland = string.Empty;
    [JsonProperty("members")] public Dictionary<string, int> Members = new(StringComparer.Ordinal);
    [JsonProperty("appliers")] public List<string> Appliers = new();
    [JsonProperty("role_infos")] public Dictionary<int, ClanRoleRecord> RoleInfos = CreateDefaultRoles();
    [JsonProperty("renameable_until")] public double RenameableUntil;
    [JsonProperty("emblem_changeable_until")] public double EmblemChangeableUntil;

    public void Normalize()
    {
        Name ??= string.Empty;
        Intro ??= string.Empty;
        Notice ??= string.Empty;
        Mainland ??= string.Empty;
        Members ??= new Dictionary<string, int>(StringComparer.Ordinal);
        Appliers ??= new List<string>();
        RoleInfos ??= CreateDefaultRoles();

        // A save from an earlier build may have no role table. Preserve custom role rows,
        // while filling in any of the three built-in roles required by this implementation.
        Dictionary<int, ClanRoleRecord> defaults = CreateDefaultRoles();
        foreach (KeyValuePair<int, ClanRoleRecord> pair in defaults)
        {
            if (!RoleInfos.ContainsKey(pair.Key) || RoleInfos[pair.Key] == null)
            {
                RoleInfos[pair.Key] = pair.Value;
            }
        }

        if (Capacity <= 0) Capacity = ClanRegistry.DefaultCapacity;
        if (Level <= 0) Level = 1;
    }

    [JsonIgnore]
    public int MemberCount => Members?.Count ?? 0;

    public JObject ToClientJson()
    {
        Normalize();

        // The client ClanJson.members field is Pair<string,int>[] and its PairConverter
        // represents each pair as a two-item JSON array: [entityId, roleId].
        var members = new JArray();
        foreach (KeyValuePair<string, int> pair in Members.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            members.Add(new JArray(pair.Key, pair.Value));
        }

        var appliers = new JArray();
        foreach (string entityId in Appliers.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
        {
            appliers.Add(entityId);
        }

        var roleInfos = new JObject();
        foreach (KeyValuePair<int, ClanRoleRecord> pair in RoleInfos.OrderBy(p => p.Key))
        {
            ClanRoleRecord role = pair.Value;
            if (role == null) continue;
            roleInfos[pair.Key.ToString(CultureInfo.InvariantCulture)] = new JObject
            {
                ["id"] = role.Id,
                ["grade"] = role.Grade,
                ["permissions"] = role.Permissions,
                ["user_type"] = role.UserType,
                ["name"] = role.Name ?? string.Empty
            };
        }

        return new JObject
        {
            ["id"] = Id ?? string.Empty,
            ["name"] = Name ?? string.Empty,
            ["fund"] = Fund,
            ["level"] = Level,
            ["exp"] = Exp,
            ["intro"] = Intro ?? string.Empty,
            ["notice"] = Notice ?? string.Empty,
            ["member_count"] = MemberCount,
            ["capacity"] = Capacity,
            ["mainland"] = Mainland ?? string.Empty,
            ["members"] = members,
            ["renameable_until"] = RenameableUntil,
            ["emblem_changeable_until"] = EmblemChangeableUntil,
            ["appliers"] = appliers,
            ["role_infos"] = roleInfos
        };
    }

    public static Dictionary<int, ClanRoleRecord> CreateDefaultRoles()
    {
        return new Dictionary<int, ClanRoleRecord>
        {
            [MemberRoleId] = new ClanRoleRecord
            {
                Id = MemberRoleId,
                Grade = 0,
                Permissions = 0,
                UserType = 0, // Shared.Clan.UserType.Normal
                Name = "Member"
            },
            [OfficerRoleId] = new ClanRoleRecord
            {
                Id = OfficerRoleId,
                Grade = 1,
                Permissions = PermissionApproveMember,
                UserType = 0, // Shared.Clan.UserType.Normal
                Name = "Officer"
            },
            [LeaderRoleId] = new ClanRoleRecord
            {
                Id = LeaderRoleId,
                Grade = 2,
                Permissions = PermissionApproveMember | PermissionPromoteMember |
                              PermissionEditClanInfo | PermissionOccupyWarphole |
                              PermissionResearch,
                UserType = 1, // Shared.Clan.UserType.Root
                Name = "Leader"
            }
        };
    }
}

/// <summary>Fields exactly matching Durango.Logic.Clan.RoleInfo on the client.</summary>
public sealed class ClanRoleRecord
{
    [JsonProperty("id")] public int Id;
    [JsonProperty("grade")] public int Grade;
    [JsonProperty("permissions")] public int Permissions;
    [JsonProperty("user_type")] public int UserType;
    [JsonProperty("name")] public string Name;
}
