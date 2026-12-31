# ProjectDoorango Launcher

Native Windows x64 launcher. Download [ProjectDoorango.exe](https://github.com/Kappach1n0D3V/ProjectDoorango/releases/latest/download/ProjectDoorango.exe), put it in an empty writable folder and click **Install game**. Files are verified before the button changes to **Play**. Use **Start server (host your world)** to download and start a local world, or enter a remote IP/port and choose **Use server**. Play connects to the selected server without starting a local one.

## Try it

Run `ProjectDoorango.exe` in the repository root. The packaged launcher is self-contained for Windows x64. It finds `game/` and `server/` beside the executable; development builds also find the repository above them.

The launcher has a single home screen inspired by the supplied RO3Emu reference: no navigation sidebar or secondary menu. The header contains **Register**, **Login**, and **Logout**. The center panel accepts a gateway address and **Connect** tests it. The bottom dock shows the installed client version, readiness, and **Play**.

- **Register:** creates a server account using an Account ID, password, and email address. When a legacy client account key exists, the first registration can attach the existing characters to the new account.
- **Login:** signs in with **Account ID and password only**. Email is collected at registration but is not required when signing in.
- **Logout:** revokes the current launcher session and clears its active game access key from the client configuration. It does not delete characters or server saves.
- **Connect:** tests the gateway's `/knock` endpoint and saves the selected server address.
- **Play:** installs the client when missing. If the selected gateway is localhost and the server is stopped, Play installs the server files if needed, starts the server, and then launches the client. Remote servers must already be online.

The launcher manages each selected client's `offserver.txt` internally. It is not presented as a settings screen or file editor. The selected `account=` identity and `gateway=` address are preserved when that client is updated.

Use **Browse** under **Client folder** to select a client installation or an empty destination folder for the current launcher process. An existing installation must contain `DurangoV2.exe`, `UnityPlayer.dll`, and `DurangoV2_Data`; an empty folder is populated when **Install game** runs. The default remains `<root>\\game`. For a repeatable second launcher instance, pass its folder using `--client` (for example, in a shortcut); client selection is deliberately not stored in one shared project-wide setting.

For an existing client folder, pass its parent directory with `--root`. To select a different client installation, use `--client` with the full client folder path:

```powershell
ProjectDoorango.exe --root "E:\\Durango\\DurangoXXL" --client "E:\\Durango\\DurangoXXL-Client2"
```

This lets separate launcher processes use different client folders while sharing the same local server. Each folder gets its own `offserver.txt`, install-version/backup state, and encrypted login-session cache. The original default client continues to use the existing session-cache location. Launching two clients still depends on the Durango executable permitting two concurrent processes; the launcher does not patch or bypass a game-level single-instance restriction.

No separate .NET installation is required for players. Git checkouts use a local source build and require the .NET 9 SDK. Put the launcher in a writable folder, outside Program Files. Client backups consume disk space and are retained for manual recovery.

Local preferences, logs, downloads and backups live in `.launcher/`, which is excluded from Git.

## Account identity scope

Accounts are registered and authenticated by the server. Registration requires an Account ID, password, and email address. Subsequent login requires only the Account ID and password; email is not part of the login form. The server stores a salted PBKDF2-HMAC-SHA256 password hash and a stable owner key for character-save ownership. Each login creates a separate revocable launcher session and game access key.

The launcher stores the session token and game access key in Windows DPAPI-protected files. The default client retains the existing `%LOCALAPPDATA%\\ProjectDoorango\\auth-session.v1.dat` path; additional client folders use `%LOCALAPPDATA%\\ProjectDoorango\\instances\\<client-id>\\auth-session.v1.dat`. At startup it verifies the selected session with `/auth/me` and retrieves the account identity from the server. The game access key is written only to the selected client's `offserver.txt` because the Durango client reads its `account=` setting. Keep each game folder private and do not share `offserver.txt`.

## Limitations

The server runtime is pinned to v0.1.0 with an embedded SHA-256 checksum. Future server code changes require a new runtime and launcher release.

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
launcher/bin/Release/net9.0-windows/ProjectDoorango.exe --server-smoke launcher-server-smoke.log
launcher/bin/Release/net9.0-windows/ProjectDoorango.exe --download-smoke launcher-download-smoke.log
```

The 48 self-checks exercise client-folder selection and per-client session isolation, settings preservation, unsafe/duplicate ZIP paths, extraction cancellation, successful/failed installation swaps, checksums, Git blob verification, the complete download/install path using a local HTTP fixture, shared archive reuse, and installation rollback behavior.

The server smoke check copies source/data into a temporary directory, downloads the published runtime and starts a real server on isolated ports, verifies readiness, requests graceful shutdown, and checks live ProjectDoorango commit metadata. It does not touch existing player saves. The download smoke check fetches the real repository archive, installs the client and server in isolation, verifies every installed repository file, and retains the archive in the normal download cache. Existing gameplay regressions also pass.

## Credits

Built on [ShuuuuShi's Durango work](https://github.com/ShuuuuShi), with the client originally obtained from [Durango-OffServer-Client](https://github.com/ShuuuuShi/Durango-OffServer-Client). Launcher downloads now come exclusively from [ProjectDoorango](https://github.com/Kappach1n0D3V/ProjectDoorango). Original game by NEXON / What! Studio.
