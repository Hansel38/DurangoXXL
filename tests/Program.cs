using System.Net;
using System.Text;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using Durango.Network;
using Durango.Online;
using Messages;
using Newtonsoft.Json.Linq;
using Shared.Estate;
using EstateAccessRights = Shared.Estate.AccessRights;

const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
static void Set(object target, string field, object value) =>
    target.GetType().GetField(field, Private)!.SetValue(target, value);
static void Call(object target, string method, params object[] args) =>
    target.GetType().GetMethod(method, Private)!.Invoke(target, args);
static void Expect(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

static PlayerContext MakePersonalAdmissionContext(string entityId, string regionId = null, string clanId = null)
{
    return new PlayerContext
    {
        PlayerInfo = new Durango.Logic.Clusters.PlayerInfo { PlayerEntityId = entityId },
        AppearPlayer = new AppearPlayer
        {
            EntityId = entityId,
            Member = new Member { EntityId = entityId, ClanId = clanId }
        },
        PersonalRegionId = regionId,
        PersonalRegionTemplateId = string.IsNullOrEmpty(regionId) ? null : "pe10gr_1"
    };
}

// Match the exact FoundPlayersJson wire contract decoded from the supported client DLL.
var playerSearchContexts = new[]
{
    new PlayerContext
    {
        PlayerInfo = new Durango.Logic.Clusters.PlayerInfo
        {
            PlayerEntityId = "search-mayra",
            PlayerName = "Mayra"
        },
        AppearPlayer = new AppearPlayer
        {
            EntityId = "search-mayra",
            Name = "Mayra",
            Freq = 77
        }
    },
    new PlayerContext
    {
        PlayerInfo = new Durango.Logic.Clusters.PlayerInfo
        {
            PlayerEntityId = "search-axel",
            PlayerName = "Axel"
        },
        AppearPlayer = new AppearPlayer
        {
            EntityId = "search-axel",
            Name = "Axel",
            Freq = 99
        }
    },
    new PlayerContext
    {
        PlayerInfo = new Durango.Logic.Clusters.PlayerInfo
        {
            PlayerEntityId = "search-maya",
            PlayerName = "Maya"
        },
        AppearPlayer = new AppearPlayer
        {
            EntityId = "search-maya",
            Name = "Maya",
            Freq = 77
        }
    }
};
JArray filteredPlayerSearch = (JArray)Gateway.BuildPublicPlayerSearchResponse(
    playerSearchContexts, "mayr", "77")["players"]!;
Expect(filteredPlayerSearch.Count == 1 &&
       (string)filteredPlayerSearch[0]!["entity_id"] == "search-mayra" &&
       (string)filteredPlayerSearch[0]!["name"] == "Mayra" &&
       (int)filteredPlayerSearch[0]!["freq"] == 77,
    "public player search returns FoundPlayersJson players with case-insensitive name and exact frequency filtering");
JArray allPlayerSearch = (JArray)Gateway.BuildPublicPlayerSearchResponse(
    playerSearchContexts, "", "")["players"]!;
Expect(allPlayerSearch.Count == 3 &&
       (string)allPlayerSearch[0]!["name"] == "Axel",
    "public player search supports the unfiltered player-list tab and sorts results deterministically");
JArray invalidFrequencySearch = (JArray)Gateway.BuildPublicPlayerSearchResponse(
    playerSearchContexts, "", "not-a-frequency")["players"]!;
Expect(invalidFrequencySearch.Count == 0,
    "public player search returns an empty result for an invalid frequency filter");

PlayerContext MakeFrequencyFixture(int slot, string entityId, int frequency)
{
    return new PlayerContext
    {
        PlayerSlot = slot,
        PlayerInfo = new Durango.Logic.Clusters.PlayerInfo
        {
            PlayerEntityId = entityId,
            PlayerName = entityId
        },
        AppearPlayer = new AppearPlayer
        {
            EntityId = entityId,
            Name = entityId,
            Freq = frequency
        }
    };
}
var legacyFrequencyPlayers = new[]
{
    MakeFrequencyFixture(1, "frequency-legacy-1", 0),
    MakeFrequencyFixture(2, "frequency-legacy-2", 0),
    MakeFrequencyFixture(3, "frequency-preserved", 42),
    MakeFrequencyFixture(4, "frequency-duplicate", 42)
};
IReadOnlyList<PlayerContext> migratedFrequencyPlayers =
    PlayerFrequencyAllocator.Reconcile(legacyFrequencyPlayers);
Expect(migratedFrequencyPlayers.Count == 3 &&
       legacyFrequencyPlayers[0].AppearPlayer.Freq == 1 &&
       legacyFrequencyPlayers[1].AppearPlayer.Freq == 2 &&
       legacyFrequencyPlayers[2].AppearPlayer.Freq == 42 &&
       legacyFrequencyPlayers[3].AppearPlayer.Freq == 3,
    "legacy zero and duplicate player frequencies are migrated deterministically while unique assignments are preserved");
Expect(legacyFrequencyPlayers.All(player => player.AppearPlayer.Freq is >= 1 and <= 9999) &&
       legacyFrequencyPlayers.Select(player => player.AppearPlayer.Freq).Distinct().Count() == legacyFrequencyPlayers.Length,
    "all migrated player frequencies are four-digit positive numbers and unique across characters");
Expect(PlayerFrequencyAllocator.Reconcile(legacyFrequencyPlayers).Count == 0,
    "player frequency migration is stable and does not reassign already valid saved numbers");
var newFrequencyPlayer = MakeFrequencyFixture(5, "frequency-new-player", 0);
Expect(PlayerFrequencyAllocator.EnsureUnique(newFrequencyPlayer, legacyFrequencyPlayers) &&
       newFrequencyPlayer.AppearPlayer.Freq == 4 &&
       legacyFrequencyPlayers.All(player => player.AppearPlayer.Freq != newFrequencyPlayer.AppearPlayer.Freq),
    "new characters receive the next unoccupied frequency without colliding with existing players");


// Client InteractionGroup registers ID 517 as PartySystem.CanInvite + InviteIntoParty.
// Verify a nearby live player receives exactly that action, even with EntityType=0.
Player MakePlayerTouchFixture(string entityId, World world, float x, float y)
{
    var context = new PlayerContext();
    var appear = default(AppearPlayer);
    appear.EntityId = entityId;
    appear.Move = new Move
    {
        EntityId = entityId,
        Movements = new[]
        {
            new Movement
            {
                Path = new[]
                {
                    new Location { Position = new WorldPosition(x, y) }
                }
            }
        }
    };
    context.AppearPlayer = appear;
    var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
    Set(player, "_context", context);
    Set(player, "_world", world);
    Set(player, "<EntityId>k__BackingField", entityId);
    return player;
}
var touchWorld = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
var touchVisitor = MakePlayerTouchFixture("touch-visitor", touchWorld, 1000f, 1000f);
var touchTarget = MakePlayerTouchFixture("touch-target", touchWorld, 1200f, 1200f);
Set(touchVisitor, "_resolveOnlinePlayer",
    new Func<string, Player>(id => id == "touch-target" ? touchTarget : null));
var buildTouchResponse = typeof(Player).GetMethod("TryBuildPlayerTouchResponse", Private)!;
object[] touchArgs = { new Messages.Touch { EntityId = "touch-target", EntityType = 0 }, default(Touched) };
bool hasPlayerInteraction = (bool)buildTouchResponse.Invoke(touchVisitor, touchArgs)!;
var playerTouchResponse = (Touched)touchArgs[1];
Expect(hasPlayerInteraction &&
       playerTouchResponse.EntityId == "touch-target" &&
       playerTouchResponse.EntityName == "PC" &&
       playerTouchResponse.Interactions.SequenceEqual(new[] { 517 }),
    "nearby player touch returns the client-registered party invite interaction even for entity type zero");
var farTouchTarget = MakePlayerTouchFixture("touch-far", touchWorld, 10000f, 10000f);
Set(touchVisitor, "_resolveOnlinePlayer",
    new Func<string, Player>(id => id == "touch-far" ? farTouchTarget : null));
object[] farTouchArgs = { new Messages.Touch { EntityId = "touch-far", EntityType = 0 }, default(Touched) };
Expect(!(bool)buildTouchResponse.Invoke(touchVisitor, farTouchArgs)!,
    "player touch does not expose interactions for a target outside the server-side reach");
var otherWorld = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
var remoteTouchTarget = MakePlayerTouchFixture("touch-remote", otherWorld, 1200f, 1200f);
Set(touchVisitor, "_resolveOnlinePlayer",
    new Func<string, Player>(id => id == "touch-remote" ? remoteTouchTarget : null));
object[] remoteTouchArgs = { new Messages.Touch { EntityId = "touch-remote", EntityType = 0 }, default(Touched) };
Expect(!(bool)buildTouchResponse.Invoke(touchVisitor, remoteTouchArgs)!,
    "player touch does not expose interactions for a player on another world");

// Cluster-scoped Party v1 state machine. The fake clock makes invitation expiry deterministic.
double partyClock = 1000.0;
var partyRegistry = new PartyRegistry(() => partyClock);
var partyCreated = partyRegistry.Create("party-leader");
Expect(partyCreated.Success && partyCreated.AffectedEntityIds.Contains("party-leader"),
    "party leader can create a cluster-scoped party");
var initialParty = partyRegistry.GetFor("party-leader").Party;
Expect(initialParty != null && initialParty.LeaderEntityId == "party-leader" &&
       initialParty.Members.Count == 0,
    "new party snapshot has the creator as leader and no fabricated members");
Expect(!partyRegistry.Invite("party-leader", "party-leader", true).Success,
    "party leader cannot invite themselves");
var firstInvite = partyRegistry.Invite("party-leader", "party-member-1", true);
Expect(firstInvite.Success && firstInvite.AffectedEntityIds.Contains("party-member-1"),
    "leader invitation is delivered to the selected online character");
var inviteeSnapshot = partyRegistry.GetFor("party-member-1").Party;
Expect(inviteeSnapshot != null && inviteeSnapshot.Members.Count == 1 &&
       inviteeSnapshot.Members[0].EntityId == "party-member-1" &&
       !inviteeSnapshot.Members[0].Accepted,
    "pending invitee receives a party snapshot marked as not yet accepted");
Expect(!partyRegistry.AcceptInvitation("party-leader").Success,
    "only the invited character can accept a pending invitation");
Expect(partyRegistry.AcceptInvitation("party-member-1").Success &&
       partyRegistry.GetFor("party-member-1").Party.Members[0].Accepted,
    "accepted invitation becomes an active party membership");
Expect(!partyRegistry.Invite("party-leader", "party-offline", false).Success,
    "party invitations reject offline characters");
Expect(partyRegistry.Invite("party-leader", "party-member-2", true).Success &&
       partyRegistry.AcceptInvitation("party-member-2").Success &&
       partyRegistry.Invite("party-leader", "party-member-3", true).Success &&
       partyRegistry.AcceptInvitation("party-member-3").Success &&
       partyRegistry.Invite("party-leader", "party-member-4", true).Success &&
       partyRegistry.AcceptInvitation("party-member-4").Success,
    "party supports four accepted members plus its leader");
Expect(!partyRegistry.Invite("party-leader", "party-member-5", true).Success &&
       partyRegistry.GetFor("party-leader").Party.Members.Count == 4,
    "party capacity is five characters including the leader");
Expect(!partyRegistry.Kick("party-member-1", "party-member-2").Success,
    "non-leader cannot kick another party member");
Expect(partyRegistry.TransferLeadership("party-leader", "party-member-1").Success &&
       partyRegistry.GetFor("party-member-1").Party.LeaderEntityId == "party-member-1" &&
       partyRegistry.GetFor("party-leader").Party.Members.Any(member =>
           member.EntityId == "party-leader" && member.Accepted),
    "leader transfer promotes an accepted member and keeps the former leader in the party");
Expect(partyRegistry.Leave("party-leader").Success &&
       partyRegistry.GetFor("party-leader").Party == null,
    "a member can leave without affecting the remaining party");
Expect(partyRegistry.Kick("party-member-1", "party-member-2").Success &&
       partyRegistry.GetFor("party-member-2").Party == null,
    "leader can remove a member and the removed character receives no party membership");
Expect(partyRegistry.RemoveDisconnected("party-member-1").Success &&
       partyRegistry.GetFor("party-member-3").Party.LeaderEntityId == "party-member-3",
    "disconnecting the leader promotes the oldest accepted online member");
Expect(partyRegistry.RemoveDisconnected("party-member-3").Success &&
       partyRegistry.GetFor("party-member-4").Party.LeaderEntityId == "party-member-4",
    "disconnecting a promoted leader promotes the next accepted member");
Expect(partyRegistry.RemoveDisconnected("party-member-4").Success &&
       partyRegistry.GetFor("party-member-4").Party == null,
    "disconnecting the final accepted member dissolves the party cleanly");

var rejectParty = partyRegistry.Create("party-reject-leader");
Expect(rejectParty.Success &&
       partyRegistry.Invite("party-reject-leader", "party-reject-target", true).Success &&
       partyRegistry.RejectOrCancelInvitation("party-reject-target", null).Success &&
       partyRegistry.GetFor("party-reject-target").Party == null,
    "invited character can reject their own invitation");
Expect(partyRegistry.Invite("party-reject-leader", "party-reject-target", true).Success &&
       partyRegistry.RejectOrCancelInvitation("party-reject-leader", "party-reject-target").Success &&
       partyRegistry.GetFor("party-reject-target").Party == null,
    "leader can cancel a pending invitation");
Expect(partyRegistry.Invite("party-reject-leader", "party-reject-target", true).Success &&
       !partyRegistry.RejectOrCancelInvitation("party-reject-target", "party-reject-leader").Success,
    "invitee cannot cancel another character's invitation");

var expiringParty = partyRegistry.Create("party-expiry-leader");
Expect(expiringParty.Success &&
       partyRegistry.Invite("party-expiry-leader", "party-expiry-target", true).Success,
    "invitation expiry test creates a pending invitation");
partyClock += PartyRegistry.InvitationLifetimeSeconds + 1.0;
var expirySweep = partyRegistry.ExpireInvitations();
var expiredQuery = partyRegistry.GetFor("party-expiry-target");
Expect(expiredQuery.Party == null &&
       expirySweep.AffectedEntityIds.Contains("party-expiry-target") &&
       expirySweep.AffectedEntityIds.Contains("party-expiry-leader") &&
       partyRegistry.GetFor("party-expiry-leader").Party.Members.Count == 0,
    "periodic expiry sweep removes old invitations and marks all party views for resynchronization");
Expect(partyRegistry.RemoveDisconnected("party-expiry-leader").Success &&
       partyRegistry.GetFor("party-expiry-leader").Party == null,
    "disconnect cleanup removes the remaining solo party");

var voluntaryLeaderLeaveRegistry = new PartyRegistry(() => 1200.0);
Expect(voluntaryLeaderLeaveRegistry.Create("voluntary-leader").Success &&
       voluntaryLeaderLeaveRegistry.Invite("voluntary-leader", "voluntary-member-1", true).Success &&
       voluntaryLeaderLeaveRegistry.AcceptInvitation("voluntary-member-1").Success &&
       voluntaryLeaderLeaveRegistry.Invite("voluntary-leader", "voluntary-member-2", true).Success &&
       voluntaryLeaderLeaveRegistry.AcceptInvitation("voluntary-member-2").Success,
    "voluntary leader departure fixture creates two accepted members");
Expect(voluntaryLeaderLeaveRegistry.Leave("voluntary-leader").Success &&
       voluntaryLeaderLeaveRegistry.GetFor("voluntary-member-1").Party.LeaderEntityId == "voluntary-member-1" &&
       voluntaryLeaderLeaveRegistry.GetFor("voluntary-leader").Party == null,
    "voluntarily leaving leader promotes the oldest accepted member");

var pendingDisconnectRegistry = new PartyRegistry(() => 1300.0);
Expect(pendingDisconnectRegistry.Create("pending-disconnect-leader").Success &&
       pendingDisconnectRegistry.Invite("pending-disconnect-leader", "pending-disconnect-target", true).Success &&
       pendingDisconnectRegistry.RemoveDisconnected("pending-disconnect-target").Success &&
       pendingDisconnectRegistry.GetFor("pending-disconnect-target").Party == null &&
       pendingDisconnectRegistry.GetFor("pending-disconnect-leader").Party.Members.Count == 0 &&
       pendingDisconnectRegistry.Invite("pending-disconnect-leader", "pending-disconnect-target", true).Success,
    "disconnecting a pending invitee clears the invitation and allows a fresh invite");

var kickPendingRegistry = new PartyRegistry(() => 1400.0);
Expect(kickPendingRegistry.Create("kick-pending-leader").Success &&
       kickPendingRegistry.Invite("kick-pending-leader", "kick-pending-target", true).Success &&
       kickPendingRegistry.Kick("kick-pending-leader", "kick-pending-target").Success &&
       kickPendingRegistry.GetFor("kick-pending-target").Party == null &&
       kickPendingRegistry.Invite("kick-pending-leader", "kick-pending-target", true).Success,
    "leader can cancel a pending invite using KickPartyMember without leaving stale membership");

// A solo client is allowed to invoke InviteIntoParty. The first valid invite
// must create its party automatically; failed/offline attempts must not create one.
var soloInviteRegistry = new PartyRegistry(() => 1500.0);
Expect(!soloInviteRegistry.Invite("solo-leader", "offline-target", false).Success &&
       soloInviteRegistry.GetFor("solo-leader").Party == null,
    "failed solo invite does not create an empty party");
var soloInviteResult = soloInviteRegistry.Invite("solo-leader", "online-target", true);
var soloInviteSnapshot = soloInviteRegistry.GetFor("solo-leader").Party;
Expect(soloInviteResult.Success &&
       soloInviteSnapshot != null &&
       soloInviteSnapshot.LeaderEntityId == "solo-leader" &&
       soloInviteSnapshot.Members.Count == 1 &&
       soloInviteSnapshot.Members[0].EntityId == "online-target" &&
       !soloInviteSnapshot.Members[0].Accepted,
    "first invite from a solo player creates a party and adds the target as a pending invitee");

// Verify the wire payload is built from each active player's actual context.
var partyStatusRegistry = new PartyRegistry(() => 2000.0);
Expect(partyStatusRegistry.Create("status-leader").Success &&
       partyStatusRegistry.Invite("status-leader", "status-invitee", true).Success,
    "party status payload test creates a leader and a pending invitee");
var partyStatusPlayers = new Dictionary<string, Player>(StringComparer.Ordinal);
Player MakePartyStatusPlayer(string entityId, string name, int level, string regionId, float x, float y, int freq)
{
    var context = new PlayerContext { RegionId = regionId };
    var appear = default(AppearPlayer);
    appear.EntityId = entityId;
    appear.Name = name;
    appear.Level = level;
    appear.Freq = freq;
    appear.Move = new Move
    {
        EntityId = entityId,
        Movements = new[]
        {
            new Movement
            {
                Path = new[] { new Location { Position = new WorldPosition(x, y) } }
            }
        }
    };
    appear.Survival = new Survival
    {
        EntityId = entityId,
        Gauges = new Dictionary<string, Gauge>()
    };
    context.AppearPlayer = appear;

    var onlinePlayer = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
    Set(onlinePlayer, "_context", context);
    Set(onlinePlayer, "<EntityId>k__BackingField", entityId);
    Set(onlinePlayer, "_resolveOnlinePlayer",
        new Func<string, Player>(id => partyStatusPlayers.TryGetValue(id, out Player value) ? value : null));
    partyStatusPlayers.Add(entityId, onlinePlayer);
    return onlinePlayer;
}
var partyStatusLeader = MakePartyStatusPlayer("status-leader", "LeaderName", 42, "ri15sv01", 2000f, 4000f, 77);
MakePartyStatusPlayer("status-invitee", "InviteeName", 19, "personal_status", 6000f, 8000f, 88);
var buildPartyMessage = typeof(Player).GetMethod("BuildPartyMessage", Private)!;
var pendingPartyMessage = (Messages.Party)buildPartyMessage.Invoke(
    partyStatusLeader, new object[] { partyStatusRegistry.GetFor("status-leader").Party })!;
Expect(pendingPartyMessage.Id != null && pendingPartyMessage.Info.HasValue &&
       pendingPartyMessage.Info.Value.LeaderStatus.EntityId == "status-leader" &&
       pendingPartyMessage.Info.Value.LeaderStatus.Level == 42 &&
       pendingPartyMessage.Info.Value.LeaderStatus.RegionId == "ri15sv01" &&
       pendingPartyMessage.Info.Value.LeaderStatus.Tile == new Point2(10, 20) &&
       pendingPartyMessage.Info.Value.LeaderRadioId.Name == "LeaderName" &&
       pendingPartyMessage.Info.Value.LeaderRadioId.Freq == 77,
    "party wire snapshot includes leader radio, level, region and tile from live context");
Expect(pendingPartyMessage.Info.Value.MemberStatus.Length == 1 &&
       pendingPartyMessage.Info.Value.MemberStatus[0].Item1.EntityId == "status-invitee" &&
       pendingPartyMessage.Info.Value.MemberStatus[0].Item1.RegionId == "personal_status" &&
       !pendingPartyMessage.Info.Value.MemberStatus[0].Item2,
    "party wire snapshot includes cross-region pending invitee with accepted=false");
Expect(partyStatusRegistry.AcceptInvitation("status-invitee").Success,
    "wire status test accepts the pending invitation");
var acceptedPartyMessage = (Messages.Party)buildPartyMessage.Invoke(
    partyStatusLeader, new object[] { partyStatusRegistry.GetFor("status-leader").Party })!;
Expect(acceptedPartyMessage.Info.Value.MemberStatus[0].Item2,
    "party wire snapshot marks accepted members as accepted=true");

Durango.Utils.Json.DataDir = Path.GetFullPath(args[0]);
WorkbenchTags.AssetsDir = Path.Combine(Durango.Utils.Json.DataDir, "assets");
MoCatalog.Load(Durango.Utils.Json.DataDir);
Expect(new Durango.Utils.Gettext("나뭇잎").ToString() == "Leaf", "server item names use extracted English catalog");
Expect(new Durango.Utils.Gettext("줄기").ToString() == "Stalk", "gathering products use English");
Expect(new Durango.Utils.Gettext("갈대").ToString() == "Reed", "gathering targets use English");
Expect(new Durango.Utils.Gettext("나뭇잎", new() { ["th_TH"] = "Thai fallback", ["en_US"] = "English override" }).ToString() == "English override", "explicit English wins over Thai");
Expect(new Durango.Utils.Gettext("untranslated-key", new() { ["th_TH"] = "Thai fallback" }).ToString() == "untranslated-key", "missing English does not select another language");
var personalTemplates = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(Durango.Utils.Json.DataDir, "assets", "constants.json")))["personal_region"]["region_template_ids"].Values<string>().ToArray();
Expect(personalTemplates.SequenceEqual(Enumerable.Range(1, 5).Select(i => "pe10gr_" + i)), "personal-island choices fit the estate picker and available terrains");
TerrainLoader.TerrainDir = Path.Combine(Durango.Utils.Json.DataDir, "terrains");

RegionCatalog.Load(Path.Combine(Durango.Utils.Json.DataDir, "assets"));

// Centralized launcher-account authentication and stable character ownership.
string authTempDir = Path.Combine(Path.GetTempPath(), "durango-auth-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(authTempDir);
string authDatabasePath = Path.Combine(authTempDir, "accounts.sqlite3");
try
{
    const string legacyKey = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string accountId = "regression-player";
    const string email = "regression-player@example.test";
    const string password = "Durango-Test-Pass-2026!";
    var authStore = new AccountAuthStore(authDatabasePath);
    AccountAuthSession registered = authStore.Register(accountId, email, password, legacyKey);
    Expect(registered.AccountId == accountId && registered.Email == email &&
           registered.SessionToken.Length == 64 && registered.GameAccountKey.Length == 64,
        "server registration creates a session and game key without returning a password");
    Expect(authStore.ResolveOwnerKey(registered.GameAccountKey) == legacyKey,
        "registered account adopts the existing character owner key");
    // Release pooled SQLite handles before inspecting the database/WAL files on Windows.
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    string authStorageText = string.Join(
        Environment.NewLine,
        Directory.GetFiles(authTempDir).Select(file => Encoding.UTF8.GetString(File.ReadAllBytes(file))));
    Expect(!authStorageText.Contains(password, StringComparison.Ordinal) &&
           !authStorageText.Contains(registered.SessionToken, StringComparison.Ordinal) &&
           !authStorageText.Contains(registered.GameAccountKey, StringComparison.Ordinal),
        "server database and SQLite WAL store password and session credentials only as hashes");
    var restartedAuthStore = new AccountAuthStore(authDatabasePath);
    AccountAuthSession restartedLogin = restartedAuthStore.Login(accountId, email, password);
    Expect(restartedAuthStore.ResolveOwnerKey(restartedLogin.GameAccountKey) == legacyKey,
        "server account credentials and character ownership survive a server restart");
    AccountAuthIdentity identity = authStore.FindSession(registered.SessionToken);
    Expect(identity?.AccountId == accountId && identity.Email == email,
        "server session token resolves the registered account identity");

    AccountAuthSession loginById = authStore.Login(accountId, email, password);
    AccountAuthSession loginByEmail = authStore.Login(accountId, email.ToUpperInvariant(), password);
    AccountAuthSession loginByIdOnly = authStore.Login(accountId, password);
    Expect(authStore.ResolveOwnerKey(loginById.GameAccountKey) == legacyKey &&
           authStore.ResolveOwnerKey(loginByEmail.GameAccountKey) == legacyKey &&
           authStore.ResolveOwnerKey(loginByIdOnly.GameAccountKey) == legacyKey,
        "account ID and password login works without requiring email and retains character ownership");
    bool mismatchedEmailRejected = false;
    try { authStore.Login(accountId, "wrong@example.test", password); }
    catch (AccountAuthException e) { mismatchedEmailRejected = e.StatusCode == HttpStatusCode.Unauthorized; }
    Expect(mismatchedEmailRejected, "server rejects a correct password paired with the wrong email");
    Expect(loginById.GameAccountKey != registered.GameAccountKey,
        "each login receives a separate revocable game access key");

    bool badPasswordRejected = false;
    try { authStore.Login(accountId, "incorrect-password"); }
    catch (AccountAuthException e) { badPasswordRejected = e.StatusCode == HttpStatusCode.Unauthorized; }
    Expect(badPasswordRejected, "account ID-only login still rejects an incorrect password");

    bool duplicateRejected = false;
    try { authStore.Register(accountId, "other@example.test", password, null); }
    catch (AccountAuthException e) { duplicateRejected = e.StatusCode == HttpStatusCode.Conflict; }
    Expect(duplicateRejected, "server rejects duplicate account IDs");

    bool duplicateEmailRejected = false;
    try { authStore.Register("another-player", email, password, null); }
    catch (AccountAuthException e) { duplicateEmailRejected = e.StatusCode == HttpStatusCode.Conflict; }
    Expect(duplicateEmailRejected, "server rejects duplicate email addresses");

    bool activeSessionKeyRejected = false;
    try
    {
        authStore.Register(
            "session-key-reuse",
            "session-key-reuse@example.test",
            password,
            loginByEmail.GameAccountKey);
    }
    catch (AccountAuthException e)
    {
        activeSessionKeyRejected = e.StatusCode == HttpStatusCode.Conflict;
    }
    Expect(activeSessionKeyRejected,
        "a live game-session key cannot accidentally become another account's legacy owner key");

    const string secondAccountId = "independent-player";
    const string secondEmail = "independent-player@example.test";
    const string secondPassword = "Separate-Account-Secret-2026!";
    AccountAuthSession secondAccount = authStore.Register(
        secondAccountId, secondEmail, secondPassword, null);
    string secondOwnerKey = authStore.ResolveOwnerKey(secondAccount.GameAccountKey);
    Expect(!string.IsNullOrWhiteSpace(secondOwnerKey) &&
           secondOwnerKey != legacyKey,
        "a new account without a legacy identity receives its own stable owner key");

    AccountAuthSession secondLogin = authStore.Login(secondAccountId, secondEmail, secondPassword);
    Expect(authStore.ResolveOwnerKey(secondLogin.GameAccountKey) == secondOwnerKey &&
           authStore.ResolveOwnerKey(loginById.GameAccountKey) == legacyKey,
        "new-account login preserves its own character ownership without crossing accounts");

    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    string completeAuthStorageText = string.Join(
        Environment.NewLine,
        Directory.GetFiles(authTempDir).Select(file => Encoding.UTF8.GetString(File.ReadAllBytes(file))));
    Expect(!completeAuthStorageText.Contains(secondPassword, StringComparison.Ordinal) &&
           !completeAuthStorageText.Contains(secondAccount.SessionToken, StringComparison.Ordinal) &&
           !completeAuthStorageText.Contains(secondAccount.GameAccountKey, StringComparison.Ordinal),
        "additional account passwords and session credentials are never persisted in plaintext");

    Expect(authStore.RevokeSession(registered.SessionToken) &&
           authStore.FindSession(registered.SessionToken) == null &&
           authStore.ResolveOwnerKey(registered.GameAccountKey) == null,
        "logout revokes both launcher session and its game access key");
    Expect(authStore.ResolveOwnerKey(loginById.GameAccountKey) == legacyKey,
        "revoking one login does not invalidate another active device session");
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    foreach (string file in Directory.GetFiles(authTempDir))
    {
        try { File.Delete(file); } catch (IOException) { }
    }
    Directory.Delete(authTempDir, recursive: true);
}

// Clan registry persistence and client HTTP DTO shape.
string clanTempPath = System.IO.Path.Combine(
    System.IO.Path.GetTempPath(), "durango-clans-" + Guid.NewGuid().ToString("N") + ".json");
try
{
    var clanRegistry = ClanRegistry.Load(clanTempPath);
    var createdClan = clanRegistry.Create("Regression Clan", "regression-founder");
    createdClan.Members["regression-member"] = ClanRecord.MemberRoleId;
    createdClan.Appliers.Add("regression-applicant");
    Expect(clanRegistry.Save(), "clan registry writes through the atomic save path");

    var reloadedClans = ClanRegistry.Load(clanTempPath);
    var restoredClan = reloadedClans.Find(createdClan.Id);
    Expect(restoredClan != null && restoredClan.MemberCount == 2 &&
           restoredClan.Appliers.Contains("regression-applicant"),
        "clan registry restores members and appliers after reload");

    var clientClanJson = restoredClan.ToClientJson();
    var memberRows = (Newtonsoft.Json.Linq.JArray)clientClanJson["members"];
    Expect(memberRows.Count == 2 && memberRows[0] is Newtonsoft.Json.Linq.JArray &&
           (string)memberRows[0][0] == "regression-founder",
        "clan HTTP DTO serializes members as [entityId, roleId] pairs");
    Expect((int)clientClanJson["member_count"] == 2 &&
           ((Newtonsoft.Json.Linq.JArray)clientClanJson["appliers"])
               .Any(item => (string)item == "regression-applicant") &&
           (int)clientClanJson["role_infos"]["2"]["user_type"] == 1,
        "clan HTTP DTO includes counts, appliers, and the root role schema");

    // A clan without a custom emblem still receives this request from the client.
    // Verify Gateway routes it intentionally rather than falling through to its 400 catch-all.
    var gatewayRouteProbe = new Gateway(null, null, null, null);
    var clanEmblemRoute = typeof(Gateway).GetMethod("UnhandledUrl", Private)!
        .Invoke(gatewayRouteProbe, new object[] { "/clans/regression-clan/emblem.png" });
    Expect(clanEmblemRoute != null,
        "clan emblem URL has an explicit fallback route instead of the generic bad-request response");

    var memberContext = new PlayerContext();
    memberContext.Initialize(null);
    memberContext.PlayerInfo.PlayerEntityId = "regression-member";
    var applicantContext = new PlayerContext();
    applicantContext.Initialize(null);
    applicantContext.PlayerInfo.PlayerEntityId = "regression-applicant";
    reloadedClans.Reconcile(new[] { memberContext, applicantContext });
    Expect(memberContext.AppearPlayer.Member.ClanId == restoredClan.Id &&
           memberContext.AppearPlayer.Member.RoleId == ClanRecord.MemberRoleId,
        "startup reconciliation restores clan membership into the player save cache");
    Expect(applicantContext.AppearPlayer.Member.ApplyingClanId == restoredClan.Id,
        "startup reconciliation restores pending clan application into the player cache");

    // The clan founder must keep the leader role across a real player-save reload.
    string founderSavePath = clanTempPath + ".founder.player";
    var founderBeforeRestart = new PlayerContext();
    founderBeforeRestart.Initialize(founderSavePath);
    founderBeforeRestart.PlayerInfo.PlayerEntityId = "regression-founder";
    founderBeforeRestart.Save();

    var founderAfterPlayerLoad = PlayerContext.Load(founderSavePath);
    Expect(founderAfterPlayerLoad != null,
        "clan founder player save reloads before startup reconciliation");
    reloadedClans.Reconcile(new[] { founderAfterPlayerLoad });
    var founderAfterReconcileReload = PlayerContext.Load(founderSavePath);
    Expect(founderAfterReconcileReload != null &&
           founderAfterReconcileReload.AppearPlayer.Member.ClanId == restoredClan.Id &&
           founderAfterReconcileReload.AppearPlayer.Member.ClanName == restoredClan.Name &&
           founderAfterReconcileReload.AppearPlayer.Member.RoleId == ClanRecord.LeaderRoleId,
        "startup reconciliation persists founder clan id, name, and leader role to the player save");

    // A stale cached membership must not survive if the global registry no longer lists it.
    var staleContext = new PlayerContext();
    staleContext.Initialize(null);
    staleContext.PlayerInfo.PlayerEntityId = "regression-unaffiliated";
    AppearPlayer staleAppear = staleContext.AppearPlayer;
    Member staleMember = staleAppear.Member;
    staleMember.ClanId = restoredClan.Id;
    staleMember.ClanName = restoredClan.Name;
    staleMember.RoleId = ClanRecord.LeaderRoleId;
    staleAppear.Member = staleMember;
    staleContext.AppearPlayer = staleAppear;
    reloadedClans.Reconcile(new[] { staleContext });
    Expect(string.IsNullOrEmpty(staleContext.AppearPlayer.Member.ClanId) &&
           string.IsNullOrEmpty(staleContext.AppearPlayer.Member.ClanName) &&
           staleContext.AppearPlayer.Member.RoleId == -1,
        "startup reconciliation clears stale clan cache for a character outside the registry");

    Expect(reloadedClans.Search("regression").Count() == 1,
        "clan search matches names case-insensitively");
}
finally
{
    if (System.IO.File.Exists(clanTempPath)) System.IO.File.Delete(clanTempPath);
    if (System.IO.File.Exists(clanTempPath + ".bak")) System.IO.File.Delete(clanTempPath + ".bak");
    if (System.IO.File.Exists(clanTempPath + ".founder.player")) System.IO.File.Delete(clanTempPath + ".founder.player");
    if (System.IO.File.Exists(clanTempPath + ".founder.player.bak")) System.IO.File.Delete(clanTempPath + ".founder.player.bak");
}


// constants.json → skill contains both numeric limits and the textual
// research_time_reduce formula. Loading the DTO must retain both kinds of value.
var skillDataStoreType = typeof(Player).Assembly.GetType("Durango.Online.SkillDataStore", throwOnError: true)!;
skillDataStoreType.GetMethod("EnsureLoaded", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, null);
float categoryExpLimit = (float)skillDataStoreType
    .GetProperty("CategoryExpLimit", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;
float researchReduceLimit = (float)skillDataStoreType
    .GetProperty("ResearchReduceLimit", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;
Expect(categoryExpLimit == 3f && researchReduceLimit == 0.25f,
    "skill constants load numeric limits when research_time_reduce is an expression");
object skillConstants = skillDataStoreType
    .GetProperty("Constants", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;
object skillBlock = skillConstants.GetType()
    .GetField("Skill", BindingFlags.Instance | BindingFlags.Public)!.GetValue(skillConstants)!;
string researchFormula = (string)skillBlock.GetType()
    .GetField("ResearchTimeReduce", BindingFlags.Instance | BindingFlags.Public)!.GetValue(skillBlock)!;
Expect(researchFormula == "exp * (level / 10.)",
    "skill research-time formula is preserved as source text");

var newCharacter = new PlayerContext();
newCharacter.Initialize(null);
Expect(newCharacter.PlayerInfo.PlayerLevel == 1 && newCharacter.AppearPlayer.Level == 1,
    "new characters start at level one in saved and client-visible state");
newCharacter.PlayerInfo.PlayerLevel = 37;
newCharacter.AppearPlayer.Level = 37;
newCharacter.Initialize(null);
Expect(newCharacter.PlayerInfo.PlayerLevel == 37 && newCharacter.AppearPlayer.Level == 37,
    "initializing an existing character preserves its progression");
foreach (string terrainFile in Directory.GetFiles(TerrainLoader.TerrainDir, "*.zip"))
{
    string id = Path.GetFileNameWithoutExtension(terrainFile);
    var terrain = TerrainLoader.Load(id);
    var template = RegionCatalog.GetTemplate(terrain.Info.region_template);
    var animals = new AnimalManager(terrain, template);
    int expected = template?.Herds.Values.Sum(group => group.Count) ?? 0;
    Console.WriteLine($"SPAWN AUDIT {id}: configured={expected}, spawned={animals.Count}");
    if (expected > 0) Expect(animals.Count > 0, id + " spawns its configured wildlife");
}
string terrainId = Path.GetFileNameWithoutExtension(Directory.GetFiles(TerrainLoader.TerrainDir, "*.zip")[0]);
var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
using var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
clientSocket.Connect(listener.LocalEndpoint);
using var serverSocket = listener.AcceptSocket();
listener.Stop();
var receiving = new Connection(clientSocket);
var sending = new Connection(serverSocket);
receiving.StartReceive();
try
{
    // Exercise the real handlers and wire encoding without booting a saved world.
    var context = new PlayerContext
    {
        RegionId = "personal_regression",
        PersonalRegionId = "personal_regression",
        PersonalRegionTemplateId = terrainId
    };
    var worldContext = new WorldContext
    {
        TerrainId = terrainId,
        Persistent = true, // Do not write a world save during these tests.
        GrazedPetList = new List<Pet>()
    };
    var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
    Set(world, "_context", worldContext);
    Set(world, "_terrainData", new TerrainData { Width = 32, Height = 48 });
    Set(world, "_players", new List<Player>());
    Set(world, "<NumChunksX>k__BackingField", 2);
    Set(world, "<NumChunksY>k__BackingField", 3);
    var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
    Set(player, "_context", context);
    Set(player, "_world", world);
    Set(player, "_connection", sending);
    Set(player, "<EntityId>k__BackingField", "regression-pets");

    var snow = TerrainLoader.Load("sn20snow");
    var wildlife = new AnimalManager(snow, RegionCatalog.GetTemplate(snow.Info.region_template));
    typeof(World).GetField(nameof(World.AnimalManager)).SetValue(world, wildlife);
    Set(player, "_animalSet", new HashSet<string>(StringComparer.Ordinal));
    var snowAnimal = wildlife.All[0];
    int sightings = 0;
    receiving.Recv(delegate(AppearAnimal msg, PacketHeader header)
    {
        if (msg.EntityId == snowAnimal.EntityId) sightings++;
    });
    void SyncWildlife(int x, int y)
    {
        Set(player, "_centerX", x);
        Set(player, "_centerY", y);
        Set(player, "_nextAnimalSyncAt", double.NegativeInfinity);
        player.SyncAnimalVisibility();
    }
    void ReceiveAnimal(int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (sightings < expected && DateTime.UtcNow < deadline)
        {
            sending.Process(); receiving.Process(); Thread.Sleep(5);
        }
        Expect(sightings == expected, "snow wildlife reaches client protocol, appearance " + expected);
    }
    SyncWildlife(snowAnimal.Tile.x / 16, snowAnimal.Tile.y / 16);
    ReceiveAnimal(1);
    SyncWildlife(10000, 10000);
    SyncWildlife(snowAnimal.Tile.x / 16, snowAnimal.Tile.y / 16);
    ReceiveAnimal(2);

    RegionMapInfo map = default;
    uint reply = 0;
    receiving.Recv(delegate(RegionMapInfo msg, PacketHeader header) { map = msg; reply = header.ReplyOf; });
    void Receive(uint seq)
    {
        var until = DateTime.UtcNow.AddSeconds(3);
        while (reply != seq && DateTime.UtcNow < until)
        {
            sending.Process();
            receiving.Process();
            Thread.Sleep(5);
        }
        Expect(reply == seq, "response preserves request sequence " + seq);
    }

    Call(player, "HandleGetRegionMapInfoMsg", new GetRegionMapInfo { RegionId = context.RegionId }, 41u);
    Receive(41);
    Expect(map.RegionId == context.RegionId && map.TerrainId == terrainId,
        "personal map separates region identity from terrain filename");
    Expect(map.TileCount.x == 32 && map.TileCount.y == 48 && map.DefoggedChunks.Chunks.Length == 6,
        "current personal map retains dimensions and explored chunks");

    context.RegionId = "another-island";
    Call(player, "HandleGetRegionMapInfoMsg", new GetRegionMapInfo { RegionId = context.PersonalRegionId }, 42u);
    Receive(42);
    Expect(map.TerrainId == terrainId && map.TileCount.x > 0 && map.DefoggedChunks.Chunks.Length == 0,
        "remote personal map loads its terrain template without revealing fog");

    context.RegionId = terrainId;
    Call(player, "HandleGetRegionMapInfoMsg", new GetRegionMapInfo { RegionId = terrainId }, 43u);
    Receive(43);
    Expect(map.TerrainId == terrainId && map.DefoggedChunks.Chunks.Length == 6,
        "ordinary current-island maps still work");

    // Personal-island admission is authoritative on both visit requests and reconnects.
    var islandOwner = MakePersonalAdmissionContext("admission-owner", "personal_admission-owner", "admission-clan");
    var friendVisitor = MakePersonalAdmissionContext("admission-friend", clanId: null);
    var clanVisitor = MakePersonalAdmissionContext("admission-clan-member", clanId: "admission-clan");
    var otherVisitor = MakePersonalAdmissionContext("admission-other");
    var pendingVisitor = MakePersonalAdmissionContext("admission-pending");
    var admissionSocial = new SocialRegistry();
    Expect(admissionSocial.RequestFriend(islandOwner.EntityId, friendVisitor.EntityId, targetExists: true).Success &&
           admissionSocial.AcceptFriendRequest(friendVisitor.EntityId, islandOwner.EntityId).Success,
        "personal-island admission fixture creates a reciprocal friend");
    Expect(admissionSocial.RequestFriend(islandOwner.EntityId, pendingVisitor.EntityId, targetExists: true).Success,
        "personal-island admission fixture creates a pending friend request");

    islandOwner.PersonalRegionAdmission = new List<int> { (int)LicenseCategory.Friend };
    Expect(PersonalRegionAccessPolicy.CanEnter(islandOwner, friendVisitor, admissionSocial),
        "personal-island Friend admission allows accepted friends");
    Expect(!PersonalRegionAccessPolicy.CanEnter(islandOwner, pendingVisitor, admissionSocial) &&
           !PersonalRegionAccessPolicy.CanEnter(islandOwner, otherVisitor, admissionSocial),
        "personal-island Friend admission rejects pending requests and strangers");

    islandOwner.PersonalRegionAdmission = new List<int> { (int)LicenseCategory.Clan };
    Expect(PersonalRegionAccessPolicy.CanEnter(islandOwner, clanVisitor, admissionSocial) &&
           !PersonalRegionAccessPolicy.CanEnter(islandOwner, friendVisitor, admissionSocial),
        "personal-island Clan admission is based on shared clan membership");

    islandOwner.PersonalRegionAdmission = new List<int> { (int)LicenseCategory.Other };
    Expect(PersonalRegionAccessPolicy.CanEnter(islandOwner, otherVisitor, admissionSocial) &&
           !PersonalRegionAccessPolicy.CanEnter(islandOwner, friendVisitor, admissionSocial) &&
           !PersonalRegionAccessPolicy.CanEnter(islandOwner, clanVisitor, admissionSocial),
        "personal-island Other admission is limited to non-friends outside the owner's clan");

    islandOwner.PersonalRegionAdmission = new List<int> { (int)LicenseCategory.Default };
    Expect(!PersonalRegionAccessPolicy.CanEnter(islandOwner, otherVisitor, admissionSocial),
        "the client-hidden Default category never grants visitor access");
    islandOwner.PersonalRegionAdmission.Clear();
    Expect(PersonalRegionAccessPolicy.CanEnter(islandOwner, islandOwner, admissionSocial) &&
           !PersonalRegionAccessPolicy.CanEnter(islandOwner, otherVisitor, admissionSocial),
        "closed personal-island admission keeps the owner in and rejects all visitors");

    // The exact VisitEstate owner id must match the region's registered owner.
    islandOwner.PersonalRegionAdmission = new List<int> { (int)LicenseCategory.Friend };
    var admissionPlayer = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
    Set(admissionPlayer, "_context", friendVisitor);
    Set(admissionPlayer, "_socialRegistry", admissionSocial);
    Set(admissionPlayer, "_resolvePersonalRegionOwner",
        new Func<string, PlayerContext>(id =>
            string.Equals(id, islandOwner.PersonalRegionId, StringComparison.OrdinalIgnoreCase)
                ? islandOwner
                : null));
    var visitAllowedArgs = new object[] { islandOwner.PersonalRegionId, islandOwner.EntityId, null };
    bool visitAllowed = (bool)typeof(Player).GetMethod("TryAuthorizePersonalRegion", Private)!
        .Invoke(admissionPlayer, visitAllowedArgs)!;
    Expect(visitAllowed, "VisitEstate admission validates the registered owner and accepted friend category");
    var visitSpoofedOwnerArgs = new object[] { islandOwner.PersonalRegionId, "not-the-owner", null };
    bool spoofedVisitAllowed = (bool)typeof(Player).GetMethod("TryAuthorizePersonalRegion", Private)!
        .Invoke(admissionPlayer, visitSpoofedOwnerArgs)!;
    Expect(!spoofedVisitAllowed, "VisitEstate rejects a mismatched caller-supplied owner id");

    // Saved personal-region reconnects run the same policy again on Auth/Ready.
    var admissionServer = (GameServer)RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
    Set(admissionServer, "_playerContexts", new Dictionary<string, PlayerContext>(StringComparer.Ordinal)
    {
        [islandOwner.EntityId] = islandOwner,
        [friendVisitor.EntityId] = friendVisitor,
        [clanVisitor.EntityId] = clanVisitor,
        [otherVisitor.EntityId] = otherVisitor
    });
    Set(admissionServer, "<Social>k__BackingField", admissionSocial);
    friendVisitor.RegionId = islandOwner.PersonalRegionId;
    var reconnectAllowedArgs = new object[] { friendVisitor, null };
    bool reconnectAllowed = (bool)typeof(GameServer).GetMethod("CanEnterSavedPersonalRegion", Private)!
        .Invoke(admissionServer, reconnectAllowedArgs)!;
    Expect(reconnectAllowed, "personal-island reconnect allows a visitor whose category is currently admitted");
    islandOwner.PersonalRegionAdmission = new List<int> { (int)LicenseCategory.Other };
    var reconnectDeniedArgs = new object[] { friendVisitor, null };
    bool reconnectDenied = (bool)typeof(GameServer).GetMethod("CanEnterSavedPersonalRegion", Private)!
        .Invoke(admissionServer, reconnectDeniedArgs)!;
    Expect(!reconnectDenied, "personal-island reconnect rechecks admission after the owner changes its settings");
    otherVisitor.RegionId = islandOwner.PersonalRegionId;
    var otherReconnectArgs = new object[] { otherVisitor, null };
    bool otherReconnectAllowed = (bool)typeof(GameServer).GetMethod("CanEnterSavedPersonalRegion", Private)!
        .Invoke(admissionServer, otherReconnectArgs)!;
    Expect(otherReconnectAllowed, "personal-island reconnect admits a saved Other visitor while Other is enabled");

    // Estate permissions are stored separately for outsiders, accepted friends, and clan roles.
    static void SetClanRole(PlayerContext playerContext, int roleId)
    {
        AppearPlayer appear = playerContext.AppearPlayer;
        Member member = appear.Member;
        member.RoleId = roleId;
        appear.Member = member;
        playerContext.AppearPlayer = appear;
    }

    SetClanRole(clanVisitor, 17);
    Expect(admissionSocial.RequestFriend(islandOwner.EntityId, clanVisitor.EntityId, targetExists: true).Success &&
           admissionSocial.AcceptFriendRequest(clanVisitor.EntityId, islandOwner.EntityId).Success,
        "estate permission fixture also marks the clan visitor as a friend");

    var estateAccess = new EstateRecord
    {
        Type = (int)OwnerType.PersonalPlayer,
        OwnerId = islandOwner.EntityId,
        AccessForOthers = (int)(EstateAccessRights.Enter | EstateAccessRights.Occupy),
        AccessForFriends = new Dictionary<int, int>
        {
            [(int)Shared.Player.FriendType.JustFriend] = (int)EstateAccessRights.Give,
            [(int)Shared.Player.FriendType.BestFriend] = (int)EstateAccessRights.Take
        },
        AccessForClanMembers = new Dictionary<int, int>
        {
            [17] = (int)EstateAccessRights.Take
        }
    };

    Expect(EstateAccessPolicy.Allows(estateAccess, islandOwner, friendVisitor, admissionSocial, EstateAccessRights.Give) &&
           !EstateAccessPolicy.Allows(estateAccess, islandOwner, friendVisitor, admissionSocial, EstateAccessRights.Take),
        "estate JustFriend rights are resolved by the owner's friendship level");
    Expect(admissionSocial.SetFriendType(islandOwner.EntityId, friendVisitor.EntityId,
               Shared.Player.FriendType.BestFriend).Success &&
           EstateAccessPolicy.Allows(estateAccess, islandOwner, friendVisitor, admissionSocial, EstateAccessRights.Take) &&
           !EstateAccessPolicy.Allows(estateAccess, islandOwner, friendVisitor, admissionSocial, EstateAccessRights.Give),
        "estate BestFriend rights use the separate BestFriend permission entry");
    Expect(EstateAccessPolicy.Allows(estateAccess, islandOwner, clanVisitor, admissionSocial, EstateAccessRights.Take) &&
           !EstateAccessPolicy.Allows(estateAccess, islandOwner, clanVisitor, admissionSocial, EstateAccessRights.Give),
        "estate clan-role rights take precedence over the friend rule");

    var footprintEstateDenied = new EstateRecord
    {
        OwnerId = islandOwner.EntityId,
        AccessForOthers = 0
    };
    var footprintEstateAllowed = new EstateRecord
    {
        OwnerId = islandOwner.EntityId,
        AccessForOthers = (int)EstateAccessRights.Enter
    };
    Expect(!EstateAccessPolicy.AllowsFootprint(
               new[] { (estateAccess, islandOwner), (footprintEstateDenied, islandOwner) },
               islandOwner.EntityId, otherVisitor, admissionSocial, EstateAccessRights.Enter,
               allowUnclaimed: false),
        "artifact footprint is denied when any claimed estate cell denies the requested right");
    Expect(EstateAccessPolicy.AllowsFootprint(
               new[] { (estateAccess, islandOwner), (footprintEstateAllowed, islandOwner) },
               islandOwner.EntityId, otherVisitor, admissionSocial, EstateAccessRights.Enter,
               allowUnclaimed: false),
        "artifact footprint is allowed when every claimed estate grants the requested right");
    Expect(!EstateAccessPolicy.AllowsFootprint(
               new[] { (estateAccess, islandOwner) },
               friendVisitor.EntityId, otherVisitor, admissionSocial, EstateAccessRights.Enter,
               allowUnclaimed: false, requireEstateOwnerOwnsArtifact: true),
        "estate owner-only artifact operations reject a building owned by another player");
    Expect(!EstateAccessPolicy.AllowsFootprint(
               Array.Empty<(EstateRecord Estate, PlayerContext Owner)>(),
               islandOwner.EntityId, otherVisitor, admissionSocial, EstateAccessRights.Enter,
               allowUnclaimed: false) &&
           EstateAccessPolicy.AllowsFootprint(
               Array.Empty<(EstateRecord Estate, PlayerContext Owner)>(),
               islandOwner.EntityId, otherVisitor, admissionSocial, EstateAccessRights.Enter,
               allowUnclaimed: true),
        "unclaimed artifact footprints follow the explicit allowUnclaimed policy");
    Expect(EstateAccessPolicy.Allows(estateAccess, islandOwner, otherVisitor, admissionSocial, EstateAccessRights.Enter) &&
           EstateAccessPolicy.Allows(estateAccess, islandOwner, otherVisitor, admissionSocial, EstateAccessRights.Occupy) &&
           !EstateAccessPolicy.Allows(estateAccess, islandOwner, otherVisitor, admissionSocial, EstateAccessRights.Take),
        "estate ForOthers rights grant only the configured permission flags");
    Expect(EstateAccessPolicy.Allows(estateAccess, islandOwner, islandOwner, admissionSocial,
               EstateAccessRights.Enter | EstateAccessRights.UseFacility | EstateAccessRights.Give |
               EstateAccessRights.Take | EstateAccessRights.Occupy | EstateAccessRights.Destruct),
        "estate owner retains all rights regardless of visitor permission settings");

    var missingFriendRule = new EstateRecord
    {
        OwnerId = islandOwner.EntityId,
        AccessForOthers = (int)EstateAccessRights.Take,
        AccessForFriends = new Dictionary<int, int>()
    };
    Expect(!EstateAccessPolicy.Allows(missingFriendRule, islandOwner, friendVisitor, admissionSocial, EstateAccessRights.Take),
        "missing friend permission entries fail closed instead of falling back to ForOthers");
    var missingClanRole = new EstateRecord
    {
        OwnerId = islandOwner.EntityId,
        AccessForClanMembers = new Dictionary<int, int> { [16] = (int)EstateAccessRights.Take }
    };
    Expect(!EstateAccessPolicy.Allows(missingClanRole, islandOwner, clanVisitor, admissionSocial, EstateAccessRights.Take),
        "missing clan-role permission entries fail closed");

    EstateRecord legacyEstate = Newtonsoft.Json.JsonConvert.DeserializeObject<EstateRecord>(
        @"{""type"":4,""owner_id"":""admission-owner"",""access_for_others"":1}");
    Expect(legacyEstate.AccessForOthers == (int)EstateAccessRights.Enter &&
           legacyEstate.AccessForFriends == null && legacyEstate.AccessForClanMembers == null,
        "legacy .world estate records without friend/clan fields remain readable");

    var persistedEstate = new EstateRecord
    {
        Type = (int)OwnerType.PersonalPlayer,
        OwnerId = islandOwner.EntityId,
        AccessForOthers = (int)EstateAccessRights.Enter,
        AccessForFriends = new Dictionary<int, int> { [(int)Shared.Player.FriendType.JustFriend] = (int)EstateAccessRights.Give },
        AccessForClanMembers = new Dictionary<int, int> { [17] = (int)EstateAccessRights.Take }
    };
    string estateJson = Newtonsoft.Json.JsonConvert.SerializeObject(persistedEstate);
    EstateRecord restoredEstate = Newtonsoft.Json.JsonConvert.DeserializeObject<EstateRecord>(estateJson);
    Expect(restoredEstate.AccessForOthers == (int)EstateAccessRights.Enter &&
           restoredEstate.AccessForFriends[(int)Shared.Player.FriendType.JustFriend] == (int)EstateAccessRights.Give &&
           restoredEstate.AccessForClanMembers[17] == (int)EstateAccessRights.Take,
        "estate access groups survive a .world-compatible JSON round trip");

    var conversionWorld = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
    EstateLicense restoredLicense = conversionWorld.ToLicense("estate-access-test", restoredEstate);
    Expect(restoredLicense.AccessRights.HasValue &&
           restoredLicense.AccessRights.Value.ForOthers == EstateAccessRights.Enter &&
           restoredLicense.AccessRights.Value.ForFriends[Shared.Player.FriendType.JustFriend] == EstateAccessRights.Give &&
           restoredLicense.AccessRights.Value.ForClanMembers[17] == EstateAccessRights.Take,
        "estate license conversion sends all three permission groups back to the client");

    var normalizedFriends = EstateAccessPolicy.NormalizeFriendRights(
        new Dictionary<Shared.Player.FriendType, EstateAccessRights>
        {
            [Shared.Player.FriendType.Invalid] = (EstateAccessRights)0x3F,
            [Shared.Player.FriendType.JustFriend] = (EstateAccessRights)0x7F
        });
    var normalizedClan = EstateAccessPolicy.NormalizeClanRights(
        new Dictionary<int, EstateAccessRights>
        {
            [-1] = EstateAccessRights.Destruct,
            [17] = (EstateAccessRights)0x7F
        });
    Expect(normalizedFriends.Count == 1 &&
           normalizedFriends[(int)Shared.Player.FriendType.JustFriend] == 0x3F &&
           normalizedClan.Count == 1 && normalizedClan[17] == 0x3F,
        "estate permission updates discard invalid keys and mask unknown flag bits");

    int changes = 0;
    player.ContextChanged += () => { Call(player, "FlushPersistedState"); changes++; };
    var pets = Player.PetStore.Of(player.EntityId);
    pets.Add(new Player.PetStore.Entry { Pet = new Pet { EntityId = "regression-pet" } });
    var petsInfoReplies = new HashSet<uint>();
    bool grazingPetReturnedToClient = false;
    bool petsInfoWasUnhandled = false;
    receiving.OnUnhandled = (header, payload) =>
    {
        if (header.TypeCode == PetsInfo.TypeCode) petsInfoWasUnhandled = true;
    };
    receiving.Recv(delegate(PetsInfo msg, PacketHeader header)
    {
        petsInfoReplies.Add(header.ReplyOf);
        if (header.ReplyOf == 44u)
        {
            grazingPetReturnedToClient =
                msg.GrazedPets.Data?.Any(pet => pet.EntityId == "regression-pet") == true &&
                msg.Pets.Data?.Any(pet => pet.EntityId == "regression-pet") != true;
        }
    });
    void ReceivePetsInfo(uint seq)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!petsInfoReplies.Contains(seq) && DateTime.UtcNow < deadline)
        {
            sending.Process();
            receiving.Process();
            Thread.Sleep(5);
        }
        Expect(petsInfoReplies.Contains(seq), "pet info response preserves request sequence " + seq);
    }

    Call(player, "HandleGrazePetsMsg", new GrazePets { PetIdsToGraze = new[] { "regression-pet" } }, 44u);
    ReceivePetsInfo(44);
    Expect(grazingPetReturnedToClient, "grazed pet is returned in the client pet-info response");
    Expect(changes == 1 && context.Pets.Count == 1 && context.Pets[0].Grazing,
        "grazing synchronizes the player save immediately");
    Expect(worldContext.GrazedPetList.Count == 1, "grazing updates the world list");
    Call(player, "HandleGrazePetsMsg", new GrazePets { PetIdsToGraze = Array.Empty<string>() }, 45u);
    ReceivePetsInfo(45);
    Expect(changes == 2 && !context.Pets[0].Grazing && worldContext.GrazedPetList.Count == 0,
        "recalling grazing pets synchronizes both saves");
    Call(player, "HandleGrazePetsMsg", new GrazePets { PetIdsToGraze = Array.Empty<string>() }, 46u);
    ReceivePetsInfo(46);
    Expect(changes == 2, "unchanged grazing selection does not trigger another save");
    Expect(!petsInfoWasUnhandled, "client test connection handles all pet-info replies");
    pets.Clear();

    // Clan notification preferences use the now-routable Radiotower connection.
    Call(player, "RegisterClanHandlers");
    Expect(sending.HasHandler(ToggleClanNotification.TypeCode) &&
           sending.HasHandler(GetClanNotificationEnabled.TypeCode),
        "clan notification messages are registered on the player connection");

    bool clanContextChanged = false;
    player.ContextChanged += () => clanContextChanged = true;
    ToggleClanNotification restoredClanNotifications = default;
    uint clanNotificationReply = 0;
    receiving.Recv(delegate(ToggleClanNotification msg, PacketHeader header)
    {
        restoredClanNotifications = msg;
        clanNotificationReply = header.ReplyOf;
    });
    receiving.Recv(delegate(GetClanNotificationEnabled msg, PacketHeader header) { });
    sending.StartReceive();

    var clanNotificationSettings = new Dictionary<Shared.Chat.ChannelType, bool>
    {
        [Shared.Chat.ChannelType.Region] = true,
        [Shared.Chat.ChannelType.Clan] = true,
        [Shared.Chat.ChannelType.ClanWar] = false
    };
    receiving.Send(new ToggleClanNotification
    {
        ChannelNotificationsEnabled = clanNotificationSettings
    });
    var clanToggleDeadline = DateTime.UtcNow.AddSeconds(3);
    while (!clanContextChanged && DateTime.UtcNow < clanToggleDeadline)
    {
        receiving.Process();
        sending.Process();
        Thread.Sleep(5);
    }
    Expect(clanContextChanged &&
           context.ClanChannelNotifications[(int)Shared.Chat.ChannelType.Region] &&
           context.ClanChannelNotifications[(int)Shared.Chat.ChannelType.Clan] &&
           !context.ClanChannelNotifications[(int)Shared.Chat.ChannelType.ClanWar],
        "clan notification toggle updates persistent player context");

    // Simulate a fresh Player connection: discard the connection-local cache and
    // require GetClanNotificationEnabled to restore the saved PlayerContext map.
    Set(player, "_clanChannelNotifications", null);
    receiving.Send(new GetClanNotificationEnabled());
    var clanRestoreDeadline = DateTime.UtcNow.AddSeconds(3);
    while (clanNotificationReply == 0 && DateTime.UtcNow < clanRestoreDeadline)
    {
        receiving.Process();
        sending.Process();
        Thread.Sleep(5);
    }
    Expect(clanNotificationReply != 0 &&
           restoredClanNotifications.ChannelNotificationsEnabled != null &&
           restoredClanNotifications.ChannelNotificationsEnabled[Shared.Chat.ChannelType.Region] &&
           restoredClanNotifications.ChannelNotificationsEnabled[Shared.Chat.ChannelType.Clan] &&
           !restoredClanNotifications.ChannelNotificationsEnabled[Shared.Chat.ChannelType.ClanWar],
        "clan notification settings restore on reconnect with a non-null response map");

    // Persistent cluster-wide friend registry regression checks.
    string socialTestDirectory = Path.Combine(Path.GetTempPath(), "durango-social-regression-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(socialTestDirectory);
    string socialTestPath = Path.Combine(socialTestDirectory, "social.json");
    try
    {
        SocialRegistry social = SocialRegistry.Load(socialTestPath);
        var friendRequest = social.RequestFriend("social-character-a", "social-character-b", targetExists: true);
        Expect(friendRequest.Success &&
               social.GetSocial("social-character-a").SentFriendRequests.Contains("social-character-b") &&
               social.GetSocial("social-character-b").ReceivedFriendRequests.Contains("social-character-a"),
            "friend requests are mirrored into sender and recipient social snapshots");

        Expect(!social.RequestFriend("social-character-a", "missing-character", targetExists: false).Success,
            "friend requests reject unknown character identifiers");
        Expect(!social.RequestFriend("social-character-a", "social-character-a", targetExists: true).Success,
            "characters cannot send friend requests to themselves");

        var acceptedFriend = social.AcceptFriendRequest("social-character-b", "social-character-a");
        Expect(acceptedFriend.Success &&
               social.GetSocial("social-character-a").FriendEntities.ContainsKey("social-character-b") &&
               social.GetSocial("social-character-b").FriendEntities.ContainsKey("social-character-a") &&
               social.GetSocial("social-character-a").SentFriendRequests.Length == 0 &&
               social.GetSocial("social-character-b").ReceivedFriendRequests.Length == 0,
            "accepting a request creates a reciprocal friendship and clears pending requests");

        var promotedFriend = social.SetFriendType("social-character-a", "social-character-b", Shared.Player.FriendType.BestFriend);
        Expect(promotedFriend.Success &&
               social.GetFriendType("social-character-a", "social-character-b") == Shared.Player.FriendType.BestFriend &&
               social.GetFriendType("social-character-b", "social-character-a") == Shared.Player.FriendType.JustFriend,
            "best-friend status is stored per character without changing the other character preference");

        SocialRegistry reloadedSocial = SocialRegistry.Load(socialTestPath);
        Expect(reloadedSocial.GetSocial("social-character-a").FriendEntities.ContainsKey("social-character-b") &&
               reloadedSocial.GetFriendType("social-character-a", "social-character-b") == Shared.Player.FriendType.BestFriend,
            "friendship and friend type survive a registry reload");

        var removedFriend = reloadedSocial.RemoveFriend("social-character-a", "social-character-b");
        Expect(removedFriend.Success &&
               !reloadedSocial.GetSocial("social-character-a").FriendEntities.ContainsKey("social-character-b") &&
               !reloadedSocial.GetSocial("social-character-b").FriendEntities.ContainsKey("social-character-a"),
            "removing a friend clears both sides of the relationship");

        var secondRequest = reloadedSocial.RequestFriend("social-character-a", "social-character-c", targetExists: true);
        var refusedRequest = reloadedSocial.RefuseFriendRequest("social-character-c", "social-character-a");
        Expect(secondRequest.Success && refusedRequest.Success &&
               reloadedSocial.GetSocial("social-character-a").SentFriendRequests.Length == 0 &&
               reloadedSocial.GetSocial("social-character-c").ReceivedFriendRequests.Length == 0,
            "refusing a friend request clears both pending queues");

        var thirdRequest = reloadedSocial.RequestFriend("social-character-a", "social-character-d", targetExists: true);
        var cancelledRequest = reloadedSocial.CancelFriendRequest("social-character-a", "social-character-d");
        Expect(thirdRequest.Success && cancelledRequest.Success &&
               reloadedSocial.GetSocial("social-character-d").ReceivedFriendRequests.Length == 0,
            "cancelling a sent friend request clears the recipient queue");
    }
    finally
    {
        if (Directory.Exists(socialTestDirectory)) Directory.Delete(socialTestDirectory, recursive: true);
    }

    // Radiotower region-chat wire and cross-client fan-out regression checks.
    var chatPeerListener = new TcpListener(IPAddress.Loopback, 0);
    chatPeerListener.Start();
    using var chatPeerClientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    chatPeerClientSocket.Connect(chatPeerListener.LocalEndpoint);
    using var chatPeerServerSocket = chatPeerListener.AcceptSocket();
    chatPeerListener.Stop();

    var chatPeerClient = new Connection(chatPeerClientSocket);
    var chatPeerServer = new Connection(chatPeerServerSocket);
    chatPeerClient.StartReceive();

    var chatContextA = new PlayerContext();
    chatContextA.Initialize(null);
    chatContextA.RegionId = "chat-regression-region";
    var chatContextB = new PlayerContext();
    chatContextB.Initialize(null);
    chatContextB.RegionId = "chat-regression-region";

    var chatService = new ChatService();
    var chatPartyRegistry = new PartyRegistry();
    chatService.Register(sending, chatContextA, chatPartyRegistry, null, pc => pc.RegionId);
    chatService.Register(chatPeerServer, chatContextB, chatPartyRegistry, null, pc => pc.RegionId);
    chatPeerServer.StartReceive();

    SayInExclusiveChannel senderEcho = default;
    SayInExclusiveChannel peerEcho = default;
    ChatLogs peerHistory = default;
    bool senderReceivedChat = false;
    bool peerReceivedChat = false;
    bool peerReceivedHistory = false;
    SayInExclusiveChannel senderPartyEcho = default;
    SayInExclusiveChannel peerPartyEcho = default;
    bool senderReceivedPartyChat = false;
    bool peerReceivedPartyChat = false;
    receiving.Recv(delegate(SayInExclusiveChannel msg, PacketHeader header)
    {
        if (msg.ChannelType == Shared.Chat.ChannelType.Party)
        {
            senderPartyEcho = msg;
            senderReceivedPartyChat = true;
        }
        else
        {
            senderEcho = msg;
            senderReceivedChat = true;
        }
    });
    chatPeerClient.Recv(delegate(SayInExclusiveChannel msg, PacketHeader header)
    {
        if (msg.ChannelType == Shared.Chat.ChannelType.Party)
        {
            peerPartyEcho = msg;
            peerReceivedPartyChat = true;
        }
        else
        {
            peerEcho = msg;
            peerReceivedChat = true;
        }
    });
    chatPeerClient.Recv(delegate(ChatLogs msg, PacketHeader header)
    {
        peerHistory = msg;
        peerReceivedHistory = true;
    });
    receiving.Send(new SayInExclusiveChannel
    {
        ChannelType = Shared.Chat.ChannelType.Region,
        Message = new Message_
        {
            Body = new RadioTalk { Text = "hello from the first client" }
        }
    });

    var chatFanoutDeadline = DateTime.UtcNow.AddSeconds(3);
    while ((!senderReceivedChat || !peerReceivedChat) && DateTime.UtcNow < chatFanoutDeadline)
    {
        sending.Process();
        receiving.Process();
        chatPeerServer.Process();
        chatPeerClient.Process();
        Thread.Sleep(5);
    }
    Expect(senderReceivedChat && peerReceivedChat &&
           senderEcho.Message.EntityId == chatContextA.EntityId &&
           peerEcho.Message.EntityId == chatContextA.EntityId &&
           peerEcho.Message.Body is RadioTalk peerTalk && peerTalk.Text == "hello from the first client",
        "Radiotower region chat echoes to the sender and reaches another client on the same region");

    chatPeerClient.Send(new GetLatestChatLog
    {
        ChannelType = Shared.Chat.ChannelType.Region,
        Limit = 20
    });
    var chatHistoryDeadline = DateTime.UtcNow.AddSeconds(3);
    while (!peerReceivedHistory && DateTime.UtcNow < chatHistoryDeadline)
    {
        chatPeerServer.Process();
        chatPeerClient.Process();
        Thread.Sleep(5);
    }
    Expect(peerReceivedHistory && peerHistory.Logs.Length == 1 &&
           peerHistory.Logs[0].EntityId == chatContextA.EntityId,
        "Radiotower chat history returns the bounded latest messages for the authorized region");
    // Party chat is cluster-scoped: accepted members can communicate across islands,
    // but a pending invitee must not read or publish the party channel.
    chatContextB.RegionId = "chat-regression-other-island";
    var chatInvite = chatPartyRegistry.Invite(chatContextA.EntityId, chatContextB.EntityId, inviteeIsOnline: true);
    Expect(chatInvite.Success,
        "party chat fixture creates a pending cross-island invitation");
    string pendingPartyChatError = chatService.Publish(chatContextB,
        new SayInExclusiveChannel
        {
            ChannelType = Shared.Chat.ChannelType.Party,
            Message = new Message_ { Body = new RadioTalk { Text = "must not be delivered" } }
        }, chatPartyRegistry, null, pc => pc.RegionId);
    Expect(!string.IsNullOrWhiteSpace(pendingPartyChatError),
        "pending party invitees cannot publish to party chat before accepting");
    Expect(chatPartyRegistry.AcceptInvitation(chatContextB.EntityId).Success,
        "party chat invitee can accept the cross-island invitation");

    chatPeerClient.Send(new SayInExclusiveChannel
    {
        ChannelType = Shared.Chat.ChannelType.Party,
        Message = new Message_
        {
            Body = new RadioTalk { Text = "hello across islands" }
        }
    });
    var partyChatDeadline = DateTime.UtcNow.AddSeconds(3);
    while ((!senderReceivedPartyChat || !peerReceivedPartyChat) && DateTime.UtcNow < partyChatDeadline)
    {
        sending.Process();
        receiving.Process();
        chatPeerServer.Process();
        chatPeerClient.Process();
        Thread.Sleep(5);
    }
    Expect(senderReceivedPartyChat && peerReceivedPartyChat &&
           senderPartyEcho.Message.EntityId == chatContextB.EntityId &&
           peerPartyEcho.Message.EntityId == chatContextB.EntityId &&
           senderPartyEcho.Message.Body is RadioTalk senderPartyTalk &&
           senderPartyTalk.Text == "hello across islands" &&
           peerPartyEcho.Message.Body is RadioTalk peerPartyTalk &&
           peerPartyTalk.Text == "hello across islands",
        "Radiotower party chat reaches accepted members across different islands and echoes to sender");

    peerReceivedHistory = false;
    chatPeerClient.Send(new GetLatestChatLog
    {
        ChannelType = Shared.Chat.ChannelType.Party,
        Limit = 20
    });
    var partyHistoryDeadline = DateTime.UtcNow.AddSeconds(3);
    while (!peerReceivedHistory && DateTime.UtcNow < partyHistoryDeadline)
    {
        chatPeerServer.Process();
        chatPeerClient.Process();
        Thread.Sleep(5);
    }
    Expect(peerReceivedHistory && peerHistory.Logs.Length == 1 &&
           peerHistory.Logs[0].EntityId == chatContextB.EntityId,
        "Radiotower party chat history is available to accepted members across islands");

    Expect(chatService.PrunePartyHistory(chatPartyRegistry) == 0,
        "active party chat history remains available while the party exists");
    Expect(chatPartyRegistry.Leave(chatContextA.EntityId).Success &&
           chatPartyRegistry.GetFor(chatContextB.EntityId).Party.LeaderEntityId == chatContextB.EntityId,
        "voluntary party leader leave promotes the remaining accepted chat member");
    Expect(chatPartyRegistry.Leave(chatContextB.EntityId).Success &&
           chatPartyRegistry.GetFor(chatContextB.EntityId).Party == null,
        "last accepted member leaving dissolves the party");
    Expect(chatService.PrunePartyHistory(chatPartyRegistry) == 1,
        "party chat history is removed after its party dissolves");

    chatService.Remove(sending);
    chatService.Remove(chatPeerServer);
    chatPeerClient.Close();
    chatPeerServer.Close();

    WorkbenchTags.AssetsDir = Path.Combine(Durango.Utils.Json.DataDir, "assets");
    var manager = (AnimalManager)RuntimeHelpers.GetUninitializedObject(typeof(AnimalManager));
    Set(manager, "_rng", new Random(7));
    var motionTable = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(
        Path.Combine(WorkbenchTags.AssetsDir, "derived", "animal_motions.json")));
    var verifiedTypes = motionTable.Properties().Where(p => p.Value["run"] != null).ToArray();
    Expect(verifiedTypes.Length == 205, "205 animal types have asset-verified run mappings");
    foreach (var row in verifiedTypes)
    {
        ushort type = ushort.Parse(row.Name);
        var animal = new AnimalManager.Animal
        {
            EntityId = "animation-regression", EntityType = type,
            Position = new WorldPosition(2000, 2000), HomeTile = new Point2(10, 10)
        };
        Move chase = manager.BuildChase(animal, new WorldPosition(2400, 2000), 100, 100);
        if (chase.Movements?[0].MotionName != (string)row.Value["run"])
            throw new Exception("Wrong chase clip for animal " + type);
        ExpectChasePath(chase);
    }
    Expect(true, "all verified animal types use run clips with unchanged chase timing");
    var wolf = new AnimalManager.Animal
    {
        EntityId = "wolf-regression", EntityType = 2020,
        Position = new WorldPosition(2000, 2000), HomeTile = new Point2(10, 10)
    };
    var wolfMotions = AnimalMotions.Of(wolf.EntityType);
    Expect(wolfMotions.Run == "Wolf_Run", "wolf run clip is loaded from the extracted asset table");
    Move wander = (Move)typeof(AnimalManager).GetMethod("BuildWander", Private)!
        .Invoke(manager, new object[] { wolf, 100d })!;
    Expect(wander.Movements[0].MotionName == "Wolf_Walk", "wandering still uses the walk clip");
    string savedRun = wolfMotions.Run;
    try
    {
        wolfMotions.Run = null;
        Move fallback = manager.BuildChase(wolf, new WorldPosition(4000, 4000), 100, 200);
        Expect(fallback.Movements[0].MotionName == "Wolf_Walk", "older tables without run clips retain walking");
        wolfMotions.Run = "";
        fallback = manager.BuildChase(wolf, new WorldPosition(6000, 6000), 100, 300);
        Expect(fallback.Movements[0].MotionName == "Wolf_Walk", "empty run entries safely retain walking");
    }
    finally { wolfMotions.Run = savedRun; }
    var closeAnimal = new AnimalManager.Animal { EntityType = 2020 };
    Expect(manager.BuildChase(closeAnimal, new WorldPosition(10, 0), 100, 100).Movements == null,
        "animals in attack range do not start a run");
}
finally
{
    receiving.Close();
    sending.Close();
}

static void ExpectChasePath(Move move)
{
    var movement = move.Movements[0];
    if (movement.Path[0].Time != 100 || movement.Path[1].Time != 103 ||
        movement.Path[1].Position.x != 2300 || movement.PlaybackRate != 1f ||
        movement.MotionOption != (byte)(MotionOption.LOOPING | MotionOption.ALIGN_TO_PATH))
        throw new Exception("Run selection changed chase path, timing or movement flags");
}
