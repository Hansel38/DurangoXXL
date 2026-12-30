# ProjectDoorango Launcher

Native Windows x64 launcher. Download [ProjectDoorango.exe](https://github.com/Kappach1n0D3V/ProjectDoorango/releases/latest/download/ProjectDoorango.exe), put it in an empty writable folder and click **Install game**. Files are verified before the button changes to **Play**. Use **Start server (host your world)** to download and start a local world, or enter a remote IP/port and choose **Use server**. Play connects to the selected server without starting a local one.

## Try it

Run `ProjectDoorango.exe` in the repository root. The packaged launcher is self-contained for Windows x64. It finds `game/` and `server/` beside the executable; development builds also find the repository above them.

The launcher has a single home screen inspired by the supplied RO3Emu reference: no navigation sidebar or secondary menu. The header contains **Register**, **Login**, and **Logout**. The center panel accepts a gateway address and **Connect** tests it. The bottom dock shows the installed client version, readiness, and **Play**.

- **Register:** creates a local Durango account identity with a new random 256-bit account key.
- **Login:** chooses one of the saved local identities and activates its key.
- **Logout:** clears the active key from the client configuration. It does not delete characters or server saves.
- **Connect:** tests the gateway's `/knock` endpoint and saves the selected server address.
- **Play:** installs the client when missing. If the selected gateway is localhost and the server is stopped, Play installs the server files if needed, starts the server, and then launches the client. Remote servers must already be online.

The launcher manages `game/offserver.txt` internally. It is not presented as a settings screen or file editor. The selected `account=` identity and `gateway=` address are preserved when the client is updated.

For an existing client folder, pass its parent directory with `--root`. Example:

```powershell
ProjectDoorango.exe --root "E:\\Durango\\Resource"
```

This expects the client executable at `<root>\\game\\DurangoV2.exe`. The launcher can connect to a server running outside that root; it does not need to own the server.

No separate .NET installation is required for players. Git checkouts use a local source build and require the .NET 9 SDK. Put the launcher in a writable folder, outside Program Files. Client backups consume disk space and are retained for manual recovery.

Local preferences, logs, downloads and backups live in `.launcher/`, which is excluded from Git.

## Account identity scope

Register and Login currently manage **local account-key identities**, not username/password accounts registered on the server. Login selects a saved identity on this Windows user profile. The current server accepts the account key as a bearer identity and does not yet expose username/password registration or password verification endpoints. The profile vault is encrypted with Windows DPAPI; the active key must also be written in plaintext to `offserver.txt` for the game client to read it.

The profile vault is stored at `%LOCALAPPDATA%\\ProjectDoorango\\account-profiles.v1.dat`. It is protected for the current Windows user and cannot automatically be decrypted by a different Windows user or on another PC. Keep the game folder private and do not share `offserver.txt`.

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

The 43 self-checks exercise settings preservation, unsafe/duplicate ZIP paths, extraction cancellation, successful/failed installation swaps, checksums, Git blob verification, the complete download/install path using a local HTTP fixture, shared archive reuse, and installation rollback behavior.

The server smoke check copies source/data into a temporary directory, downloads the published runtime and starts a real server on isolated ports, verifies readiness, requests graceful shutdown, and checks live ProjectDoorango commit metadata. It does not touch existing player saves. The download smoke check fetches the real repository archive, installs the client and server in isolation, verifies every installed repository file, and retains the archive in the normal download cache. Existing gameplay regressions also pass.

## Credits

Built on [ShuuuuShi's Durango work](https://github.com/ShuuuuShi), with the client originally obtained from [Durango-OffServer-Client](https://github.com/ShuuuuShi/Durango-OffServer-Client). Launcher downloads now come exclusively from [ProjectDoorango](https://github.com/Kappach1n0D3V/ProjectDoorango). Original game by NEXON / What! Studio.
