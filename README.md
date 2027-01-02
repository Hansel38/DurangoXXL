# ProjectDoorango

Community fixes and experiments for the Durango: Wild Lands OffServer setup, based on **[ShuuuuShi's work](https://github.com/ShuuuuShi)**.

## Credits

- **[ShuuuuShi](https://github.com/ShuuuuShi)** — upstream server port, OffServer client distribution, and the foundation this project builds on. See [Durango-CustomServer](https://github.com/ShuuuuShi/Durango-CustomServer) and [Durango-OffServer-Client](https://github.com/ShuuuuShi/Durango-OffServer-Client).
- **NEXON / What! Studio** — the original Durango: Wild Lands game and its assets.
- **Kappach1n0D3V / ProjectDoorango** — this project's fixes, regression checks, and functionality tracking.

This is an independent community project, not an official NEXON release. Upstream code comments and attribution are retained. No new license is asserted over upstream code or game assets.

## Gameplay features and status

This project extends the community Durango server and client setup. The list below separates implemented server behavior from client flows that still need in-game verification; a registered protocol handler alone is not treated as a finished feature.

### Implemented in the server

- **Friends:** persistent, cluster-wide friend requests with send, accept, refuse, cancel, remove, and friend-type changes. Friend relationships are stored separately from character saves.
- **Parties:** cluster-wide online parties with up to five members; create, invite, accept, reject/cancel invitations, leave, kick, and transfer leadership. Invitations expire after five minutes. Disconnects clean up party membership and select a successor leader when needed. Party state is runtime-only and is not saved as character progression.
- **Chat:** Region, Clan, Party, and Personal Island channels are routed by region or membership. Plain-text messages are limited to 500 characters; up to 100 recent messages per channel are kept in memory and are lost when the server restarts. Private conversations and Clan War chat are not available.
- **Clans:** persistent clan creation, applications, approve/reject, leave, kick, rename, clan information edits, and assignment of existing roles. Clan chat is membership-scoped. Creation is free in this server build and the default capacity is a server policy of 20 members.
- **Personal islands:** create an island from an allowed terrain template, return to the owner's island, visit another personal island, and manage its admission list. Personal-island map responses resolve the terrain template separately from the logical island ID.
- **Daily quests:** tracked daily objectives receive progress from supported gathering, crafting, building, hunting, and farming events. Progress is saved with the character and daily objectives reset on the configured reset day. Claiming a completed tracked daily quest grants skill experience.
- **Farming and world interactions:** harvesting a mature crop is supported; burnable objects can be lit and extinguished. Pet grazing and recall now notify the player-save path so the changed state is not left stale.
- **Wildlife animations:** chasing uses verified run clips for 205 of 214 animal types; wandering continues to use walking animations.

### Partial, client-dependent, or not yet available

- **Party Invite in the standard client UI:** the server protocol and the client's built-in Party Invite action exist, but the unmodified Friend List row does not open the player profile action. The optional [Friend List → Party Invite client patch](tools/ClientFriendPartyInvitePatch/README.md) exposes that existing action. The patcher makes a guarded change to the local client DLL and keeps a SHA-256-verified original backup. Two-client in-game invitation and acceptance should still be checked after applying it.
- **Social features not enabled:** player follow/unfollow, block/unblock, favorite islands, and private conversations.
- **Advanced clan features not enabled:** clan invitations, custom role definitions/order, emblems, fund donations, clan rewards, research, and clan war features.
- **Farming features not enabled:** watering, fertilizing, uprooting, rapid growth, sprinklers, and the farming encyclopedia.
- **Story and tutorial progression:** the original prologue, tutorial-island departure/boat flow, guide-progress handling, epic story warps, and full story quest engine are incomplete. The Daily quest engine does not mean the main story is restored.
- **Player market:** player sale listings, sale/purchase history, and payment collection are not implemented. The current market catalogue/buy behavior should not be mistaken for a player-to-player marketplace.
- **Shared music:** publishing and shared playback are unavailable.
- **Remote Playit hosting:** the current gateway/gameplay response does not yet advertise separate public tunnel hostnames and ports; the Playit section below is a preparation guide, not a verified remote-hosting workflow.
- **Animal animation gaps:** eight mammoth-family types still need adult/baby run mappings resolved, and one decorative type has no verified run clip.

Region chat and friend addition have been exercised in the local game setup. Other multiplayer flows, including Clan/Party chat and Party invitations after the optional client patch, still need two-client end-to-end verification. See [FUNCTIONALITY-AUDIT.md](FUNCTIONALITY-AUDIT.md) for implementation notes and known limitations.

## Install on Windows

1. Download [**ProjectDoorango.exe**](https://github.com/Kappach1n0D3V/ProjectDoorango/releases/latest/download/ProjectDoorango.exe) from the [latest release](https://github.com/Kappach1n0D3V/ProjectDoorango/releases/latest).
2. Put the EXE in any folder; it does not need to be beside the client or in a writable application folder. Windows x64 is required and no separate .NET installation is needed.
3. Run the launcher and use **Browse** to select a writable client folder. The launcher can also run from inside an existing client folder, but installing or updating that client requires moving the EXE outside it first because updates replace the entire folder. Without a selection, the launcher uses a `game` subfolder beside the EXE (or the checkout's `game` folder when run from the source tree). Allow space on the client drive for the download, temporary staging, and backups. The client alone is approximately 1 GiB installed.
4. Wait for download and file verification to finish. The button changes to **Play Durango**. Installation does not launch the game or start a server.

You only need the launcher EXE to install and start a client. The server is deployed and started separately; the launcher does not download, build, start, or stop server processes.

## Play in your own local world

1. Start the DurangoServer separately using the server deployment instructions.
2. Confirm the gateway is responding at `http://127.0.0.1:8190`.
3. Register or log in from the launcher, then press **Play**. The launcher verifies the server and starts only the selected game client.
4. The launcher closes after the game process starts; the game continues running independently of the launcher window.

## Join another server

1. Enter the host's IP or hostname in the launcher's **Connect to server** field, for example `192.168.1.20:8190`. A bare IP uses port `8190`; full HTTP/HTTPS addresses also work.
2. Click **Connect** to check the server, then press **Play**. The remote server must already be online and reachable.
3. The launcher saves the selected gateway in the client connection file; it does not display or require manual editing of that file.

Close Durango before changing servers. Ask the host for the gateway address; the game and gateway ports are different.

## Playit setup (no router port forwarding)

**Status: preparation guide, not a working end-to-end hosting feature yet.** The current launcher starts the server with a localhost public address, and the server advertises its internal ports. Playit usually assigns different public hostnames/ports. Creating the tunnels below alone will not make this build remotely playable.

Only the host installs Playit; players use ProjectDoorango normally. Generic TCP tunnels currently require [Playit Premium](https://playit.gg/). Check the current plan before purchasing; ProjectDoorango's public-endpoint support is still pending.

1. Create an account at [playit.gg](https://playit.gg/), download its Windows agent and run it on the PC hosting Durango.
2. Follow the agent's account-linking instructions. Keep the agent running and select it when creating tunnels in the Playit dashboard.
3. Create **two custom TCP tunnels**, each for one port, with these local destinations (assuming the default Durango ports):

   | Tunnel | Local destination | Purpose |
   | --- | --- | --- |
   | Gateway | `127.0.0.1:8190` | Login and gateway HTTP requests |
   | Gameplay | `127.0.0.1:8191` | Game connection and notifications |

4. Leave **Proxy Protocol disabled**; Durango expects its original HTTP/game traffic. Record the public hostname and assigned port for each tunnel. The two public addresses may differ.
5. **Required before proceeding:** the server must advertise the public gameplay hostname/port in its connection responses, use the public gateway URL for generated URLs, and accept requests using the gateway tunnel hostname. These settings are not available in the current bundled server/launcher. The existing `--public-host` flag alone does not handle separate public ports and hostnames.
6. Once that support is implemented and tested, start the local server and keep both it and the Playit agent running. Friends enter `http://PUBLIC_GATEWAY_HOST:PUBLIC_GATEWAY_PORT` in the launcher's **Connect to server** field, click **Connect**, then **Play**. Share the gateway address, not the gameplay address. Friends do not start a local server or install Playit.
7. Validate from a different internet connection: gateway availability alone is insufficient; login and entry into the game world must both succeed. Remote Playit gameplay has not yet been verified for this project.

The launcher currently has no Playit configuration page. See [Playit's support documentation](https://playit.gg/support/) for agent and tunnel troubleshooting.

## Updates, saves, and troubleshooting

- **Launcher update:** close the launcher, download the latest EXE, and replace it in the same folder. Launcher self-update is not yet implemented.
- **Game install:** the current client-only launcher installs a client into the selected client folder when files are missing. It does not expose a separate background server updater.
- **Saved progress:** saves belong to the server you play on. Keep local `AppData*` folders when moving or reinstalling a local server. Saves are excluded from GitHub.
- **Launcher isolation:** each launcher location has its own state under `%LOCALAPPDATA%\\ProjectDoorango\\launcher-instances\\<launcher-id>\\`. Each selected client has separate settings, cache, backups, logs, and encrypted login session. A per-client lock stored beside the physical game folder prevents supported launcher versions—even under different Windows user profiles—from modifying the same game folder at once. Use a different client folder for every simultaneously open launcher. Close older launcher builds before using the same client folder with this version; older builds do not honor the new lock. Keep the EXE at the same path when updating it to retain that launcher's settings and login session; moving it creates a separate launcher profile.
- **Account:** Register creates a server account with an Account ID, email address, and password. Login requires only the Account ID and password; email is not requested again. The launcher stores revocable sessions in Windows DPAPI-protected files inside each launcher's per-client state. Logout revokes that session and clears its active game access key without deleting characters or server saves. See [launcher account documentation](launcher/README.md#account-identity-scope) and [server authentication details](docs/server/AccountAuthentication.md).
- **Cannot connect:** verify the gateway address and port, confirm the server is online, and inspect `launcher.log` in the selected client's per-launcher state directory under Local AppData. The game log remains in the client folder.
- Existing server folders are preserved. The bundled runtime remains version 0.1.0; future server-code updates require a new runtime release.

See [launcher/README.md](launcher/README.md) for launcher build instructions and verification details.

## Build and run from source

Requires the **.NET 9 SDK**. The launcher is a Windows x64 WPF application targeting `net9.0-windows`; build and publish it from Windows.

### Build and test the launcher

Build the launcher project:

```powershell
dotnet build .\launcher\ProjectDoorango.Launcher.csproj -c Release
```

Run the launcher regression checks and print the report:

```powershell
$report = Join-Path $env:TEMP "launcher-self-test.txt"
dotnet .\launcher\bin\Release\net9.0-windows\ProjectDoorango.dll --self-test $report
if ($LASTEXITCODE -ne 0) { throw "Launcher self-test failed" }
Get-Content $report
```

Publish a self-contained, single-file Windows x64 executable:

```powershell
dotnet publish .\launcher\ProjectDoorango.Launcher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o .\launcher\publish
```

The standalone executable is `launcher\publish\ProjectDoorango.exe`. Players do not need a separate .NET installation. The optional live download smoke test is:

```powershell
dotnet .\launcher\bin\Release\net9.0-windows\ProjectDoorango.dll --download-smoke (Join-Path $env:TEMP "launcher-download-smoke.txt")
```

See [launcher/README.md](launcher/README.md) for launcher layout, command-line options, isolation behavior, and additional verification details.

### Build and run the server

From the repository root:

Requires the **.NET 9 SDK**. From the repository root:

```powershell
dotnet build server/DurangoServer.csproj -c Release
dotnet run --project server/DurangoServer.csproj -c Release -- --data server/data --terrains server/data/terrains
```

The complete client is included in `game/`. After cloning, copy `game/offserver.example.txt` to `game/offserver.txt` to set the local gateway connection. Register or log in through ProjectDoorango to let the launcher manage the session's `account=` game access key; do not manually reuse another player's key or commit `offserver.txt`. Existing legacy characters should be attached during the first registration from the PC that still has their original key. For a separately confirmed legacy-save migration, follow the preview-first procedure in [AccountAuthentication.md](docs/server/AccountAuthentication.md). Upstream client provenance: [ShuuuuShi/Durango-OffServer-Client](https://github.com/ShuuuuShi/Durango-OffServer-Client/releases).

`PlayDurango.bat` is the existing Windows launcher; its server commands expect .NET at `C:\Program Files\dotnet\dotnet.exe`.

## Checks

```powershell
dotnet run --project tests/RegressionChecks.csproj -c Release -- server/data
```

The regression suite checks personal-island map responses, grazing save notifications, run selection for all 205 mapped animal types, and walking fallback behavior. It uses isolated test state; it does not establish that every game menu or animation has been verified visually.

## Animation extraction

With the game installed locally and `uv` available:

```powershell
uv run --with UnityPy python tools/extract-animal-runs.py --write
```

This updates the server's animation name table and writes [animal-framework-audit.json](animal-framework-audit.json), documenting verified asset references and unresolved mappings. It does not modify the game bundles.

The client binaries and assets are tracked in Git (approximately 1 GiB). Legacy patch binaries, build output, logs, player/world saves, personal connection settings, and local access lists are excluded. Client files retain their exact bytes through `.gitattributes`.
