# ProjectDoorango Launcher

Native Windows x64 **client-only launcher**. Download [ProjectDoorango.exe](https://github.com/Kappach1n0D3V/ProjectDoorango/releases/latest/download/ProjectDoorango.exe) and place it in any folder where Windows can run it. The launcher stores settings, logs, download cache, and login sessions in a private per-copy directory under `%LOCALAPPDATA%\\ProjectDoorango`; large staging and backup folders are kept beside the selected client, outside the game directory, so installation swaps work even when Local AppData and the client are on different drives. Select any writable game-client folder with **Browse**, or use the default `game` subfolder beside the launcher. Client files are verified before the button changes to **Play**. Enter a gateway address for a server that is already running. The launcher never installs server source or runtime, builds a server, starts a local server, or stops a server.

## Try it

Run `ProjectDoorango.exe` from any directory. A published single-file build is self-contained for Windows x64. In a source checkout, the launcher detects the ProjectDoorango root; outside a checkout, its default installation target is `game/` beside the EXE. Use **Browse** to select a client folder on another drive or elsewhere on the PC. The launcher profile is keyed to the canonical EXE location: replacing the executable at the same path preserves its settings and login session, while moving or copying it to another location creates a new isolated profile.

The launcher has a single home screen inspired by the supplied RO3Emu reference: no navigation sidebar or secondary menu. The header contains **Register**, **Login**, and **Logout**. The center panel accepts a gateway address and **Connect** tests it. The bottom dock shows the installed client version, readiness, and **Play**.

- **Register:** creates a server account using an Account ID, password, and email address. When a legacy client account key exists, the first registration can attach the existing characters to the new account.
- **Login:** signs in with **Account ID and password only**. Email is collected at registration but is not required when signing in.
- **Logout:** revokes the current launcher session and clears its active game access key from the client configuration. It does not delete characters or server saves.
- **Connect:** tests the gateway's `/knock` endpoint and saves the selected server address.
- **Play:** installs the client when missing. Otherwise, it requires the selected server's `/knock` endpoint to respond before launching the client. If the server is offline, Play stops with an instruction to start it separately. This applies to localhost and remote gateways.

The launcher manages each selected client's `offserver.txt` internally. It is not presented as a settings screen or file editor. The selected `account=` identity and `gateway=` address are preserved when that client is updated.

Use **Browse** under **Client folder** to select a client installation or an empty destination folder. An existing installation must contain `DurangoV2.exe`, `UnityPlayer.dll`, and `DurangoV2_Data`; an empty folder is populated when **Install game** runs. Each physical copy of `ProjectDoorango.exe` remembers its own selected client folder. Two launcher copies can run at the same time when they use different client folders. A Windows file lock prevents two launchers from controlling the same physical client folder simultaneously, because they would otherwise race while updating `offserver.txt` or replacing game files.

To select an existing client folder from a shortcut or command line, pass its full path with `--client`. `--root` is optional and is only needed to point at a ProjectDoorango source checkout when automatic discovery is not suitable:

```powershell
ProjectDoorango.exe --client "E:\\Durango\\DurangoXXL\\client"
ProjectDoorango.exe --client "E:\\Durango\\DurangoXXL-Client2"
```

These commands may start the same EXE twice: each process uses its selected client's private state. Do not start two launcher processes against the same physical client folder; its game files and `offserver.txt` are shared.

This lets separate launcher copies or shortcut-launched instances use different client folders while connecting to the same already-running server. Each launcher copy has a private state root under `%LOCALAPPDATA%\\ProjectDoorango\\launcher-instances\\<launcher-id>\\`; each selected client has its own settings, logs, download cache, installed-version marker, and encrypted login-session cache below that root. Staging and backup directories live beside the selected client under `.ProjectDoorangoLauncher/<launcher-id>/<client-id>/`, and the cross-process lock lives in its sibling `locks/` directory, never inside the game folder. This keeps the staging folder and the game folder on the same volume, which is required for safe directory replacement across C:, D:, E:, or other drive layouts. A global per-client lock at `<client-parent>\\.ProjectDoorangoLauncher\\locks\\<client-id>.lock` prevents simultaneous launcher processes, including processes running under different Windows user profiles, from writing to the same physical client directory. The launcher has no application-wide single-instance lock: another launcher can remain open and operate on a different client folder without sharing its state. This lock coordination applies to this launcher version; close older builds before using the same client folder because they do not acquire the new lock. Launching two game clients still depends on the Durango executable permitting two concurrent processes; the launcher does not patch or bypass a game-level single-instance restriction.

No separate .NET installation is required for players. Git checkouts use a local source build and require the .NET 9 SDK. The EXE may be stored separately from the client, including in a protected application folder, because mutable launcher state lives in Local AppData. The selected client folder and its parent directory must be writable so the launcher can update `offserver.txt`, create same-volume staging/backup folders, and safely replace game files. The launcher EXE may be inside the selected client folder when opening and playing an already-installed game or saving connection settings. However, a whole-folder install or update is blocked in that layout because it would replace the running launcher too; move the EXE outside the client folder before installing or updating. Client backups consume disk space and are retained for manual recovery.

Launcher settings, logs, downloaded archives, and encrypted login sessions live under the launcher's private Local AppData directory. Temporary staging and new client backups live in the hidden `.ProjectDoorangoLauncher/` folder beside the selected client, never inside the game directory. Backups created by older launcher versions remain in their original `.launcher/client-instances/` location and are not deleted or moved automatically.

## Account identity scope

Accounts are registered and authenticated by the server. Registration requires an Account ID, password, and email address. Subsequent login requires only the Account ID and password; email is not part of the login form. The server stores a salted PBKDF2-HMAC-SHA256 password hash and a stable owner key for character-save ownership. Each login creates a separate revocable launcher session and game access key.

The launcher stores the session token and game access key in Windows DPAPI-protected files inside the selected launcher copy's per-client state directory. A one-time compatibility migration copies an older session cache when available without deleting the original. At startup it verifies the selected session with `/auth/me` and retrieves the account identity from the server. The game access key is written only to the selected client's `offserver.txt` because the Durango client reads its `account=` setting. Keep each game folder private and do not share `offserver.txt`.

## Limitations

The launcher does not bundle or install a server package, and has no server build, start, or stop controls. Client downloads use the repository archive but verify and extract only the client subtree. Server deployment and lifecycle are managed separately from the client launcher.

Client installs use full commit archives, not incremental patches. The UI shows installed size; GitHub may not advertise the compressed download size, in which case the transfer shows bytes received and speed. The launcher has no launcher self-updater. Manually customized client files remain in the backup; only the connection/account configuration is carried into a replacement installation.

## Build

```powershell
dotnet build launcher/ProjectDoorango.Launcher.csproj -c Release
dotnet publish launcher/ProjectDoorango.Launcher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o launcher/publish
```

Copy `launcher/publish/ProjectDoorango.exe` to any launcher folder. The selected client folder can be elsewhere; use **Browse** or pass `--client` on the command line.

## Verification

```powershell
dotnet launcher/bin/Release/net9.0-windows/ProjectDoorango.dll --self-test launcher-tests.log
dotnet launcher/bin/Release/net9.0-windows/ProjectDoorango.dll --download-smoke launcher-download-smoke.log
```

The self-checks exercise client-folder selection and per-client session isolation, settings preservation, unsafe/duplicate ZIP paths, extraction cancellation, successful/failed installation swaps, checksums, Git blob verification, the client-only download/install path using a local HTTP fixture, server-source exclusion, and the absence of server lifecycle APIs.

The download smoke check fetches the ProjectDoorango repository archive, verifies and installs only the client subtree in isolation, confirms that server source is not installed, and retains the verified archive in the normal download cache. Existing server and gameplay regression checks remain separate from the launcher.

## Credits

Built on [ShuuuuShi's Durango work](https://github.com/ShuuuuShi), with the client originally obtained from [Durango-OffServer-Client](https://github.com/ShuuuuShi/Durango-OffServer-Client). Launcher downloads now come exclusively from [ProjectDoorango](https://github.com/Kappach1n0D3V/ProjectDoorango). Original game by NEXON / What! Studio.
