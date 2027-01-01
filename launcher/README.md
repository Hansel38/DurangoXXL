# ProjectDoorango Launcher

Native Windows x64 **client-only launcher**. Download [ProjectDoorango.exe](https://github.com/Kappach1n0D3V/ProjectDoorango/releases/latest/download/ProjectDoorango.exe), put it in an empty writable folder and click **Install game**. Client files are verified before the button changes to **Play**. Enter a gateway address for a server that is already running. The launcher never installs server source or runtime, builds a server, starts a local server, or stops a server.

## Try it

Run `ProjectDoorango.exe` in the repository root. The packaged launcher is self-contained for Windows x64. It finds `game/` beside the executable; development builds also find the repository root above the launcher.

The launcher has a single home screen inspired by the supplied RO3Emu reference: no navigation sidebar or secondary menu. The header contains **Register**, **Login**, and **Logout**. The center panel accepts a gateway address and **Connect** tests it. The bottom dock shows the installed client version, readiness, and **Play**.

- **Register:** creates a server account using an Account ID, password, and email address. When a legacy client account key exists, the first registration can attach the existing characters to the new account.
- **Login:** signs in with **Account ID and password only**. Email is collected at registration but is not required when signing in.
- **Logout:** revokes the current launcher session and clears its active game access key from the client configuration. It does not delete characters or server saves.
- **Connect:** tests the gateway's `/knock` endpoint and saves the selected server address.
- **Play:** installs the client when missing. Otherwise, it requires the selected server's `/knock` endpoint to respond before launching the client. If the server is offline, Play stops with an instruction to start it separately. This applies to localhost and remote gateways.

The launcher manages each selected client's `offserver.txt` internally. It is not presented as a settings screen or file editor. The selected `account=` identity and `gateway=` address are preserved when that client is updated.

Use **Browse** under **Client folder** to select a client installation or an empty destination folder for the current launcher process. An existing installation must contain `DurangoV2.exe`, `UnityPlayer.dll`, and `DurangoV2_Data`; an empty folder is populated when **Install game** runs. The default remains `<root>\\game`. For a repeatable second launcher instance, pass its folder using `--client` (for example, in a shortcut); client selection is deliberately not stored in one shared project-wide setting.

For an existing client folder, pass its parent directory with `--root`. To select a different client installation, use `--client` with the full client folder path:

```powershell
ProjectDoorango.exe --root "E:\\Durango\\DurangoXXL" --client "E:\\Durango\\DurangoXXL-Client2"
```

This lets separate launcher processes use different client folders while connecting to the same already-running server. Each folder gets its own `offserver.txt`, install-version/backup state, launcher settings, log, staging area, download cache, and encrypted login-session cache. Mutable launcher data is isolated under `.launcher/client-instances/<client-id>/`; only the original default client keeps using the legacy `.launcher/settings.json` file for backward compatibility. The default client's legacy settings are not read or written by additional client folders. The launcher has no application-wide single-instance lock, and one instance does not hold a shared selection of the active client folder. Launching two clients still depends on the Durango executable permitting two concurrent processes; the launcher does not patch or bypass a game-level single-instance restriction.

No separate .NET installation is required for players. Git checkouts use a local source build and require the .NET 9 SDK. Put the launcher in a writable folder, outside Program Files. Client backups consume disk space and are retained for manual recovery.

Local preferences, logs, downloads and backups live in `.launcher/`, which is excluded from Git.

## Account identity scope

Accounts are registered and authenticated by the server. Registration requires an Account ID, password, and email address. Subsequent login requires only the Account ID and password; email is not part of the login form. The server stores a salted PBKDF2-HMAC-SHA256 password hash and a stable owner key for character-save ownership. Each login creates a separate revocable launcher session and game access key.

The launcher stores the session token and game access key in Windows DPAPI-protected files. The default client retains the existing `%LOCALAPPDATA%\\ProjectDoorango\\auth-session.v1.dat` path; additional client folders use `%LOCALAPPDATA%\\ProjectDoorango\\instances\\<client-id>\\auth-session.v1.dat`. At startup it verifies the selected session with `/auth/me` and retrieves the account identity from the server. The game access key is written only to the selected client's `offserver.txt` because the Durango client reads its `account=` setting. Keep each game folder private and do not share `offserver.txt`.

## Limitations

The launcher does not bundle or install a server package, and has no server build, start, or stop controls. Client downloads use the repository archive but verify and extract only the client subtree. Server deployment and lifecycle are managed separately from the client launcher.

Client installs use full commit archives, not incremental patches. The UI shows installed size; GitHub may not advertise the compressed download size, in which case the transfer shows bytes received and speed. The launcher has no launcher self-updater. Manually customized client files remain in the backup; only the connection/account configuration is carried into a replacement installation.

## Build

```powershell
dotnet build launcher/ProjectDoorango.Launcher.csproj -c Release
dotnet publish launcher/ProjectDoorango.Launcher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o launcher/publish
```

Copy `launcher/publish/ProjectDoorango.exe` to the installation root.

## Verification

```powershell
launcher/bin/Release/net9.0-windows/ProjectDoorango.exe --self-test launcher-tests.log
launcher/bin/Release/net9.0-windows/ProjectDoorango.exe --download-smoke launcher-download-smoke.log
```

The self-checks exercise client-folder selection and per-client session isolation, settings preservation, unsafe/duplicate ZIP paths, extraction cancellation, successful/failed installation swaps, checksums, Git blob verification, the client-only download/install path using a local HTTP fixture, server-source exclusion, and the absence of server lifecycle APIs.

The download smoke check fetches the ProjectDoorango repository archive, verifies and installs only the client subtree in isolation, confirms that server source is not installed, and retains the verified archive in the normal download cache. Existing server and gameplay regression checks remain separate from the launcher.

## Credits

Built on [ShuuuuShi's Durango work](https://github.com/ShuuuuShi), with the client originally obtained from [Durango-OffServer-Client](https://github.com/ShuuuuShi/Durango-OffServer-Client). Launcher downloads now come exclusively from [ProjectDoorango](https://github.com/Kappach1n0D3V/ProjectDoorango). Original game by NEXON / What! Studio.
