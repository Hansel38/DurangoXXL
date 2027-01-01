# Friend List → Party Invite client patch

The server already supports the Party Invite protocol. The client DLL also already contains the player-profile Party Invite button and its \`PartySystem.InviteIntoParty\` handler. The missing link is that \`FriendListPage.PlayerInfoSetter\` leaves \`PlayerInfoWidget._showProfileToolTip\` disabled, so tapping a friend row does not open that existing profile action.

This tool applies one guarded IL change to the local \`Assembly-CSharp.dll\`: after the Friend List row is populated, it sets \`_showProfileToolTip = true\` on that row. The ordinary row tap then opens the built-in player profile popup, whose existing Party Invite button is shown only when the client's \`PartySystem.CanInvite\` allows it.

The tool verifies the expected client types, method signatures, call paths, and the built-in Party Invite button/handler before changing anything. It refuses unfamiliar client layouts and strong-name-signed assemblies. It is idempotent. Before the first modification of each original DLL version, it saves a SHA-256-verified backup outside the repository under \`%LOCALAPPDATA%\\DurangoXXL\\client-backups\`.

## Build

~~~powershell
dotnet build .\tools\ClientFriendPartyInvitePatch\ClientFriendPartyInvitePatch.csproj -c Release
~~~

## Patch both local client folders

Close both game clients first. From \`E:\Durango\DurangoXXL\`:

~~~powershell
$patcher = ".\tools\ClientFriendPartyInvitePatch\ClientFriendPartyInvitePatch.csproj"
$client1 = ".\game\DurangoV2_Data\Managed\Assembly-CSharp.dll"
$client2 = "E:\Durango\DurangoXXL-Client2\DurangoV2_Data\Managed\Assembly-CSharp.dll"

dotnet run --project $patcher -c Release -- patch $client1
if ($LASTEXITCODE -ne 0) { throw "Client 1 patch failed" }

dotnet run --project $patcher -c Release -- patch $client2
if ($LASTEXITCODE -ne 0) { throw "Client 2 patch failed" }

dotnet run --project $patcher -c Release -- verify $client1
if ($LASTEXITCODE -ne 0) { throw "Client 1 verification failed" }

dotnet run --project $patcher -c Release -- verify $client2
if ($LASTEXITCODE -ne 0) { throw "Client 2 verification failed" }
~~~

\`game\` is the existing client junction in the main repository. The tool changes only each target \`Assembly-CSharp.dll\`; it does not edit \`offserver.txt\`, launcher settings, accounts, or server saves. Do not stage the locally patched game DLL as part of this source-code change.

## In-game check

1. Start both clients and log in as two different accounts.
2. Open the Friend List and tap/click the other character's row.
3. Confirm that the player profile popup opens.
4. Select its Party Invite action.
5. On the second client, accept the invitation and confirm both players appear in the Party.

The Friend List action uses the profile popup's existing localization and client-side Party checks; this patch adds no new server endpoint or protocol message.

## Restore

The patcher prints the verified backup path. To restore a client DLL, close that client and copy its matching \`Assembly-CSharp.<sha-prefix>.original.dll\` backup over the patched \`Assembly-CSharp.dll\`.
