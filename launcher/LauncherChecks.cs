using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ProjectDoorango;

internal static class LauncherChecks
{
    public static async Task<int> Run(string reportPath)
    {
        string root = Path.Combine(Path.GetTempPath(), "DoorangoChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var messages = new List<string>();
        void Check(bool success, string name)
        {
            if (!success) throw new Exception(name);
            messages.Add("PASS " + name);
        }
        async Task Reject(Func<Task> action, string name)
        {
            try { await action(); }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException)
            { Check(true, name); return; }
            throw new Exception("Expected rejection: " + name);
        }
        var progress = new InlineProgress();
        try
        {
            string launcherCopyA = Path.Combine(root, "portable-a", "ProjectDoorango.exe");
            string launcherCopyB = Path.Combine(root, "portable-b", "ProjectDoorango.exe");
            Check(LauncherService.GetLauncherInstanceDirectory(launcherCopyA) !=
                  LauncherService.GetLauncherInstanceDirectory(launcherCopyB),
                  "separate launcher executable locations receive independent AppData roots");
            Check(LauncherService.GetLauncherInstanceDirectory(launcherCopyA) ==
                  LauncherService.GetLauncherInstanceDirectory(launcherCopyA),
                  "a launcher keeps a stable AppData root when it remains in the same location");

            using var service = new LauncherService(root, _ => { });
            Directory.CreateDirectory(service.Game);

            string secondaryClientDirectory = Path.Combine(root, "client-secondary");
            using (var secondaryClient = new LauncherService(root, _ => { }, secondaryClientDirectory))
            {
                Check(Path.GetFullPath(secondaryClient.Game) == Path.GetFullPath(secondaryClientDirectory),
                    "launcher accepts an explicit client folder");
                Check(service.ClientState != secondaryClient.ClientState,
                    "different client folders receive independent install state and backups");
                Check(service.SettingsPath != secondaryClient.SettingsPath,
                    "different client folders receive independent launcher settings");
                Check(service.LogPath != secondaryClient.LogPath,
                    "different client folders receive independent logs");
                Check(service.DownloadCachePath != secondaryClient.DownloadCachePath,
                    "different client folders receive independent download caches");
                Check(service.StagingPath != secondaryClient.StagingPath,
                    "different client folders receive independent staging folders");
                Check(string.Equals(Path.GetPathRoot(service.StagingPath), Path.GetPathRoot(service.Game),
                          StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(Path.GetPathRoot(service.BackupPath), Path.GetPathRoot(service.Game),
                          StringComparison.OrdinalIgnoreCase),
                      "staging and backups are placed on the same volume as the selected client");
                Check(service.AuthSessionPath != secondaryClient.AuthSessionPath,
                    "different client folders receive independent encrypted login-session stores");
                Check(service.State == secondaryClient.State &&
                      service.ClientState != secondaryClient.ClientState,
                    "one launcher keeps isolated per-client state below its private instance root");
                Check(service.IsGameExecutableForSelectedClient(Path.Combine(service.Game, "DurangoV2.exe")),
                    "launcher recognizes a game process from its own client folder");
                Check(!secondaryClient.IsGameExecutableForSelectedClient(Path.Combine(service.Game, "DurangoV2.exe")),
                    "launcher does not attribute another client's game process to itself");
                Check(!secondaryClient.IsGameExecutableForSelectedClient(null),
                    "an unreadable process path is not attributed to an unrelated client");
                secondaryClient.SavePreferences(new("https://secondary.example"));
                Check(secondaryClient.LoadPreferences().Gateway == "https://secondary.example" &&
                    service.LoadPreferences().Gateway != "https://secondary.example",
                    "changing one client's gateway does not overwrite another client's settings");
                await Reject(() =>
                {
                    secondaryClient.SetClientDirectory(secondaryClient.Server);
                    return Task.CompletedTask;
                }, "client folder selector rejects the server directory");
            }

            await Reject(() =>
            {
                using var duplicate = new LauncherService(root, _ => { });
                return Task.CompletedTask;
            }, "a second launcher cannot claim a client folder already in use");

            string partialClient = Path.Combine(root, "client-partial");
            Directory.CreateDirectory(partialClient);
            File.WriteAllText(Path.Combine(partialClient, "unrelated.txt"), "not a game client");
            await Reject(() =>
            {
                using var invalidClient = new LauncherService(
                    root, _ => { }, partialClient, Path.Combine(root, "partial-client-launcher"));
                return Task.CompletedTask;
            }, "client selector still rejects incomplete folders containing unrelated files");

            string launcherInsideClient = Path.Combine(root, "launcher-inside-client");
            Directory.CreateDirectory(launcherInsideClient);
            string launcherExeInsideClient = Path.Combine(launcherInsideClient, "ProjectDoorango.exe");
            File.WriteAllText(launcherExeInsideClient, "test launcher");
            using (var portableLauncher = new LauncherService(
                       root, _ => { }, launcherInsideClient, Path.Combine(root, "launcher-inside-client-state"),
                       launcherExeInsideClient))
            {
                Check(Path.GetFullPath(portableLauncher.Game) == Path.GetFullPath(launcherInsideClient),
                    "launcher can select a client folder that also contains the launcher EXE");
                Check(!portableLauncher.GameInstalled,
                    "a launcher inside a new client folder does not make it look like a game installation");
                portableLauncher.SavePreferences(new Preferences("https://portable.example"));
                Check(File.Exists(Path.Combine(launcherInsideClient, "offserver.txt")) &&
                      portableLauncher.LoadPreferences().Gateway == "https://portable.example",
                      "launcher inside client can save its own connection settings");

                await Reject(
                    () => portableLauncher.InstallClientAsync(
                        null!, new Preferences("https://portable.example"), progress, CancellationToken.None),
                    "whole-folder installation is blocked when the running launcher EXE is inside the client");
            }

            string installedClientWithLauncher = Path.Combine(root, "installed-client-with-launcher");
            Directory.CreateDirectory(Path.Combine(installedClientWithLauncher, "DurangoV2_Data"));
            File.WriteAllText(Path.Combine(installedClientWithLauncher, "DurangoV2.exe"), "game executable");
            File.WriteAllText(Path.Combine(installedClientWithLauncher, "UnityPlayer.dll"), "unity player");
            string installedLauncherExe = Path.Combine(installedClientWithLauncher, "ProjectDoorango.exe");
            File.WriteAllText(installedLauncherExe, "test launcher");
            using (var installedLauncher = new LauncherService(
                       root, _ => { }, installedClientWithLauncher,
                       Path.Combine(root, "installed-client-with-launcher-state"), installedLauncherExe))
            {
                Check(installedLauncher.GameInstalled,
                    "launcher inside an existing client can open and use the installed game");
                installedLauncher.SavePreferences(new Preferences("https://installed.example"));
                Check(installedLauncher.LoadPreferences().Gateway == "https://installed.example",
                    "launcher inside an existing client can update connection preferences");
            }

            string crossProcessClient = Path.Combine(root, "cross-process-client");
            using (var lockOwner = new LauncherService(
                       root, _ => { }, crossProcessClient, Path.Combine(root, "cross-process-owner")))
            {
                string host = Environment.ProcessPath ?? "dotnet";
                var start = new ProcessStartInfo(host)
                {
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(LauncherChecks).Assembly.Location);
                start.ArgumentList.Add("--client-lock-probe");
                start.ArgumentList.Add(root);
                start.ArgumentList.Add(crossProcessClient);
                start.ArgumentList.Add(Path.Combine(root, "cross-process-contender"));
                using var contender = Process.Start(start)
                    ?? throw new Exception("Could not start the second launcher process for the client lock check.");
                if (!contender.WaitForExit(15000))
                {
                    contender.Kill(entireProcessTree: true);
                    throw new Exception("The second launcher process did not finish its client lock check.");
                }
                string output = contender.StandardOutput.ReadToEnd() + contender.StandardError.ReadToEnd();
                Check(contender.ExitCode == 5,
                    "independent launcher processes cannot concurrently claim the same physical client folder" +
                    (string.IsNullOrWhiteSpace(output) ? "" : ": " + output));
            }

            string externalClientDirectory = Path.Combine(
                Path.GetDirectoryName(root)!, Path.GetFileName(root) + "-external-client");
            string? externalClientDiskState = null;
            string? externalClientLockPath = null;
            try
            {
                using (var externalClient = new LauncherService(root, _ => { }, externalClientDirectory,
                           Path.Combine(root, "portable-instance-external")))
                {
                    externalClientDiskState = externalClient.ClientDiskState;
                    externalClientLockPath = Path.Combine(
                        Path.GetDirectoryName(externalClientDirectory)!,
                        ".ProjectDoorangoLauncher", "locks", externalClient.ClientIdentity + ".lock");
                    Check(Path.GetFullPath(externalClient.Game) == Path.GetFullPath(externalClientDirectory),
                        "launcher can target a client folder outside its own and project directories");
                }
            }
            finally
            {
                if (externalClientDiskState != null && Directory.Exists(externalClientDiskState))
                    Directory.Delete(externalClientDiskState, true);
                if (externalClientLockPath != null && File.Exists(externalClientLockPath))
                    File.Delete(externalClientLockPath);
                if (Directory.Exists(externalClientDirectory))
                    Directory.Delete(externalClientDirectory, true);
            }

            string isolatedClientDirectory = Path.Combine(root, "client-isolated");
            string instanceOne = Path.Combine(root, "launcher-instance-one");
            string instanceTwo = Path.Combine(root, "launcher-instance-two");
            string firstSessionPath;
            using (var firstInstance = new LauncherService(root, _ => { }, isolatedClientDirectory, instanceOne))
            {
                firstSessionPath = firstInstance.AuthSessionPath;
                await Reject(() =>
                {
                    using var duplicateCopy = new LauncherService(root, _ => { }, isolatedClientDirectory, instanceTwo);
                    return Task.CompletedTask;
                }, "different launcher copies cannot concurrently claim the same physical client folder");
            }
            using (var secondInstance = new LauncherService(root, _ => { }, isolatedClientDirectory, instanceTwo))
            {
                Check(secondInstance.AuthSessionPath != firstSessionPath &&
                      secondInstance.ClientState != Path.Combine(instanceOne, "clients", secondInstance.ClientIdentity),
                      "different launcher copies receive independent client state and login sessions");
            }

            string parallelStateA = Path.Combine(root, "parallel-launcher-a");
            string parallelStateB = Path.Combine(root, "parallel-launcher-b");
            string selectedClientA = Path.Combine(root, "parallel-selected-a");
            string selectedClientB = Path.Combine(root, "parallel-selected-b");
            using (var firstClientCopy = new LauncherService(
                       root, _ => { }, Path.Combine(root, "parallel-client-a"), parallelStateA))
            using (var secondClientCopy = new LauncherService(
                       root, _ => { }, Path.Combine(root, "parallel-client-b"), parallelStateB))
            {
                firstClientCopy.SetClientDirectory(selectedClientA);
                secondClientCopy.SetClientDirectory(selectedClientB);
                firstClientCopy.SavePreferences(new("https://first.example"));
                secondClientCopy.SavePreferences(new("https://second.example"));
                Check(firstClientCopy.LoadPreferences().Gateway == "https://first.example" &&
                      secondClientCopy.LoadPreferences().Gateway == "https://second.example",
                      "two launcher copies can stay open with different clients and independent preferences");
                Check(firstClientCopy.AuthSessionPath != secondClientCopy.AuthSessionPath &&
                      firstClientCopy.LogPath != secondClientCopy.LogPath &&
                      firstClientCopy.DownloadCachePath != secondClientCopy.DownloadCachePath,
                      "parallel launcher copies do not share sessions, logs, or downloads");
            }
            using (var reopenedA = new LauncherService(root, _ => { }, null, parallelStateA))
            using (var reopenedB = new LauncherService(root, _ => { }, null, parallelStateB))
                Check(Path.GetFullPath(reopenedA.Game) == Path.GetFullPath(selectedClientA) &&
                      Path.GetFullPath(reopenedB.Game) == Path.GetFullPath(selectedClientB),
                      "each launcher copy persists its selected client without overwriting another copy");

            void CreateJunction(string alias, string target)
            {
                using var process = Process.Start(new ProcessStartInfo(
                    "cmd.exe", $"/c mklink /J \"{alias}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }) ?? throw new Exception("Could not start cmd.exe to create a junction.");
                string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0)
                    throw new Exception("Could not create a junction for the client-path regression check: " + output);
            }

            string junctionTarget = Path.Combine(root, "junction-target");
            string junctionAlias = Path.Combine(root, "junction-alias");
            Directory.CreateDirectory(junctionTarget);
            CreateJunction(junctionAlias, junctionTarget);
            using (var linkedClient = new LauncherService(
                       root, _ => { }, junctionAlias, Path.Combine(root, "junction-launcher")))
            {
                Check(string.Equals(Path.GetFullPath(linkedClient.Game), Path.GetFullPath(junctionTarget),
                          StringComparison.OrdinalIgnoreCase),
                      "client junctions resolve to the physical folder before file operations");
                Check(string.Equals(Path.GetPathRoot(linkedClient.StagingPath), Path.GetPathRoot(linkedClient.Game),
                          StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(Path.GetPathRoot(linkedClient.BackupPath), Path.GetPathRoot(linkedClient.Game),
                          StringComparison.OrdinalIgnoreCase),
                      "junction client staging and backups remain on the physical target volume");
                string stagedClient = Path.Combine(root, "junction-staged");
                Directory.CreateDirectory(stagedClient);
                File.WriteAllText(Path.Combine(stagedClient, "updated.txt"), "new client");
                LauncherService.InstallDirectory(stagedClient, linkedClient.Game,
                    linkedClient.BackupPath);
                Check(Directory.Exists(junctionAlias) &&
                      File.Exists(Path.Combine(junctionAlias, "updated.txt")) &&
                      File.Exists(Path.Combine(linkedClient.Game, "updated.txt")),
                      "client updates replace the physical junction target without detaching the alias");
            }

            string parentTarget = Path.Combine(root, "junction-parent-target");
            string parentAlias = Path.Combine(root, "junction-parent-alias");
            string nestedClient = Path.Combine(parentTarget, "nested-client");
            Directory.CreateDirectory(nestedClient);
            CreateJunction(parentAlias, parentTarget);
            using (var realPath = new LauncherService(
                       root, _ => { }, nestedClient, Path.Combine(root, "nested-real-launcher")))
            {
                string aliasPath = Path.Combine(parentAlias, "nested-client");
                await Reject(() =>
                {
                    using var aliasPathService = new LauncherService(
                        root, _ => { }, aliasPath, Path.Combine(root, "nested-alias-launcher"));
                    return Task.CompletedTask;
                }, "a client reached through a parent junction shares the physical folder lock");
            }

            string rememberedDefault = Path.Combine(root, "remembered-default-client");
            string rememberedClient = Path.Combine(root, "remembered-client");
            string rememberedInstance = Path.Combine(root, "remembered-launcher");
            using (var remembered = new LauncherService(root, _ => { }, rememberedDefault, rememberedInstance))
                remembered.SetClientDirectory(rememberedClient);
            using (var reopened = new LauncherService(root, _ => { }, null, rememberedInstance))
                Check(Path.GetFullPath(reopened.Game) == Path.GetFullPath(rememberedClient),
                    "each launcher copy remembers its own selected client folder");

            string config = "# keep comment\r\naccount=keep-this-key\r\nname=My world\r\ngateway=http://old:80\r\ngateway=http://duplicate:80\r\n";
            File.WriteAllText(Path.Combine(service.Game, "offserver.txt"), config);
            service.SavePreferences(new("http://127.0.0.1:8190"));
            string saved = File.ReadAllText(Path.Combine(service.Game, "offserver.txt"));
            Check(saved.Contains("account=keep-this-key") && saved.Contains("# keep comment") && saved.Contains("name=My world"), "gateway edits preserve account, comments and name");
            Check(saved.Split("gateway=").Length == 2, "duplicate gateway lines collapse to one");
            Check(service.LoadPreferences().Gateway == "http://127.0.0.1:8190", "settings round-trip");

            string switchedConfig = LauncherService.UpdateAccountKey(config, "new-account-key_123");
            Check(switchedConfig.Contains("account=new-account-key_123") && switchedConfig.Contains("gateway=http://old:80")
                  && switchedConfig.Contains("name=My world"), "account key update preserves gateway, name and comments");
            Check(!LauncherService.UpdateAccountKey(switchedConfig, "").Contains("account="),
                  "logout removes account key from client config");
            await Reject(() => { LauncherService.UpdateAccountKey(config, "../invalid"); return Task.CompletedTask; },
                "account key rejects path and delimiter characters");

            string deviceRoot = Path.Combine(root, "device-profile-case");
            using (var deviceService = new LauncherService(deviceRoot, _ => { }))
            {
                string deviceVaultPath = Path.Combine(deviceRoot, "account-profiles.v1.dat");
                var deviceProfiles = new AccountProfileStore(deviceVaultPath);
                deviceProfiles.InitializeFromConfig(deviceService.ReadAccountKey());
                AccountProfile deviceProfile = deviceProfiles.ActiveProfile
                    ?? throw new Exception("First-run device profile was not created.");
                Check(deviceProfile.IsDeviceIdentity && deviceProfile.AccountKey.Length == 64 &&
                      deviceProfile.AccountKey.All(Uri.IsHexDigit),
                      "first-run without account config creates a valid unique device identity");
                deviceService.SaveAccountKey(deviceProfile.AccountKey);
                Check(deviceService.ReadAccountKey() == deviceProfile.AccountKey,
                      "first-run device identity is written to offserver.txt");
                var restartedDeviceProfiles = new AccountProfileStore(deviceVaultPath);
                restartedDeviceProfiles.InitializeFromConfig(deviceService.ReadAccountKey());
                Check(restartedDeviceProfiles.ActiveProfile is { } restoredDevice &&
                      restoredDevice.Id == deviceProfile.Id && restoredDevice.AccountKey == deviceProfile.AccountKey,
                      "first-run device identity remains stable after launcher restart");
            }

            string legacyVaultPath = Path.Combine(root, "legacy-empty-device-profile.v1.dat");
            var legacyVault = new AccountProfileVault
            {
                ActiveProfileId = "legacy-device-profile",
                Profiles = new List<AccountProfile>
                {
                    new("legacy-device-profile", "This device", "", true, DateTime.UtcNow)
                }
            };
            byte[] legacyPlaintext = JsonSerializer.SerializeToUtf8Bytes(legacyVault);
            byte[] legacyEncrypted = ProtectedData.Protect(
                legacyPlaintext,
                Encoding.UTF8.GetBytes("ProjectDoorango.AccountProfiles.v1"),
                DataProtectionScope.CurrentUser);
            File.WriteAllBytes(legacyVaultPath, legacyEncrypted);
            CryptographicOperations.ZeroMemory(legacyPlaintext);
            CryptographicOperations.ZeroMemory(legacyEncrypted);
            var migratedLegacyProfiles = new AccountProfileStore(legacyVaultPath);
            migratedLegacyProfiles.InitializeFromConfig("");
            Check(migratedLegacyProfiles.ActiveProfile is { IsDeviceIdentity: true } migratedDevice &&
                  migratedDevice.AccountKey.Length == 64 && migratedDevice.AccountKey.All(Uri.IsHexDigit),
                  "legacy empty device profile migrates to a valid account identity");

            string vaultPath = Path.Combine(root, "account-profiles.v1.dat");
            var profileStore = new AccountProfileStore(vaultPath);
            profileStore.InitializeFromConfig("legacy-account-key");
            Check(profileStore.ActiveProfile is { Name: "Existing account", AccountKey: "legacy-account-key" },
                  "first run imports the existing account identity");
            AccountProfile secondProfile = profileStore.Create("Second account");
            Check(secondProfile.AccountKey.Length == 64 && secondProfile.AccountKey.All(Uri.IsHexDigit),
                  "new account profile receives a cryptographically random account key");
            profileStore.Activate(secondProfile.Id);
            byte[] encryptedVault = File.ReadAllBytes(vaultPath);
            Check(!Encoding.UTF8.GetString(encryptedVault).Contains(secondProfile.AccountKey, StringComparison.Ordinal),
                  "account profile vault is encrypted for the current Windows user");
            var reloadedProfiles = new AccountProfileStore(vaultPath);
            reloadedProfiles.InitializeFromConfig(secondProfile.AccountKey);
            Check(reloadedProfiles.ActiveProfile?.Id == secondProfile.Id,
                  "account profile and active selection survive launcher restart");
            reloadedProfiles.Logout();
            var signedOutProfiles = new AccountProfileStore(vaultPath);
            signedOutProfiles.InitializeFromConfig("");
            Check(signedOutProfiles.ActiveProfile == null,
                  "signed-out state stays signed out after launcher restart");

            string authSessionPath = Path.Combine(root, "auth-session.v1.dat");
            var authSessionStore = new LauncherAuthSessionStore(authSessionPath);
            var authSession = new LauncherAccountSession(
                "http://127.0.0.1:8190",
                new string('a', 64),
                new string('b', 64));
            authSessionStore.Save(authSession);
            byte[] encryptedAuthSession = File.ReadAllBytes(authSessionPath);
            string encryptedAuthText = Encoding.UTF8.GetString(encryptedAuthSession);
            Check(!encryptedAuthText.Contains(authSession.SessionToken, StringComparison.Ordinal) &&
                  !encryptedAuthText.Contains(authSession.GameAccountKey, StringComparison.Ordinal),
                  "server session token and game key are DPAPI encrypted on the client");
            Check(!encryptedAuthText.Contains("test-player", StringComparison.Ordinal) &&
                  !encryptedAuthText.Contains("example.test", StringComparison.Ordinal) &&
                  !encryptedAuthText.Contains("password", StringComparison.OrdinalIgnoreCase),
                  "account ID, email, and password are not persisted in the client session cache");
            var restoredAuthSession = authSessionStore.Load();
            Check(restoredAuthSession == authSession,
                  "encrypted server login session survives launcher restart");
            authSessionStore.Clear();
            Check(!File.Exists(authSessionPath) && authSessionStore.Load() == null,
                  "client logout clears the cached server session");

            var instanceSessionStoreA = new LauncherAuthSessionStore(service.AuthSessionPath);
            using var secondClientForSessions = new LauncherService(root, _ => { }, Path.Combine(root, "client-session-b"));
            var instanceSessionStoreB = new LauncherAuthSessionStore(secondClientForSessions.AuthSessionPath);
            try
            {
                var sessionA = new LauncherAccountSession("http://127.0.0.1:8190", new string('c', 64), new string('d', 64));
                var sessionB = new LauncherAccountSession("http://127.0.0.1:8190", new string('e', 64), new string('f', 64));
                instanceSessionStoreA.Save(sessionA);
                instanceSessionStoreB.Save(sessionB);
                Check(instanceSessionStoreA.Load() == sessionA && instanceSessionStoreB.Load() == sessionB,
                    "two client folders keep independent login sessions without overwriting each other");
            }
            finally
            {
                instanceSessionStoreA.Clear();
                instanceSessionStoreB.Clear();
            }
            LauncherService.EnsureSecureAccountGateway("http://127.0.0.1:8190");
            Check(true, "localhost account authentication permits HTTP for development");
            await Reject(() => { LauncherService.EnsureSecureAccountGateway("http://example.com"); return Task.CompletedTask; },
                "remote account authentication rejects plain HTTP");
            LauncherService.EnsureSecureAccountGateway("https://example.com");
            Check(true, "remote account authentication accepts HTTPS");

            async Task<string> CaptureLoginRequest(Func<string, Task> sendRequest)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string capturedBody = string.Empty;
                Task response = Task.Run(async () =>
                {
                    using var socket = await listener.AcceptTcpClientAsync();
                    await using var stream = socket.GetStream();
                    var headerBytes = new List<byte>();
                    byte[] oneByte = new byte[1];
                    while (true)
                    {
                        int count = await stream.ReadAsync(oneByte, 0, 1);
                        if (count == 0) throw new IOException("Login request ended before its headers were complete.");
                        headerBytes.Add(oneByte[0]);
                        int length = headerBytes.Count;
                        if (length >= 4 &&
                            headerBytes[length - 4] == 13 && headerBytes[length - 3] == 10 &&
                            headerBytes[length - 2] == 13 && headerBytes[length - 1] == 10)
                            break;
                    }

                    string headers = Encoding.ASCII.GetString(headerBytes.ToArray());
                    string contentLengthHeader = headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        ?? throw new IOException("Login request did not include Content-Length.");
                    int bodyLength = int.Parse(contentLengthHeader.Split(':', 2)[1].Trim());
                    byte[] body = new byte[bodyLength];
                    int offset = 0;
                    while (offset < body.Length)
                    {
                        int read = await stream.ReadAsync(body.AsMemory(offset));
                        if (read == 0) throw new IOException("Login request body was incomplete.");
                        offset += read;
                    }
                    capturedBody = Encoding.ASCII.GetString(body);

                    byte[] responseBody = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        account_id = "regression-player",
                        email = "regression-player@example.test",
                        session_token = new string('c', 64),
                        game_account_key = new string('d', 64)
                    }));
                    byte[] responseHeaders = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {responseBody.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(responseHeaders);
                    await stream.WriteAsync(responseBody);
                });

                try
                {
                    await sendRequest($"http://127.0.0.1:{port}");
                    await response.WaitAsync(TimeSpan.FromSeconds(10));
                    return capturedBody;
                }
                finally
                {
                    listener.Stop();
                }
            }

            using (var loginProbe = new LauncherService(Path.Combine(root, "login-request-probe"), _ => { }))
            {
                string requestBody = await CaptureLoginRequest(async gateway =>
                {
                    LauncherAuthResult login = await loginProbe.LoginAccountAsync(
                        gateway, "regression-player", "password-only-test", CancellationToken.None);
                    Check(login.Identity.AccountId == "regression-player" &&
                          login.Session.SessionToken.Length == 64 && login.Session.GameAccountKey.Length == 64,
                        "password-only login parses the server session");
                });

                var loginFields = requestBody.Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => part.Split('=', 2))
                    .ToDictionary(pair => Uri.UnescapeDataString(pair[0]),
                                  pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : string.Empty);
                Check(loginFields.Count == 2 &&
                      loginFields.TryGetValue("account_id", out string? loginAccountId) &&
                      loginAccountId == "regression-player" &&
                      loginFields.TryGetValue("password", out string? loginPassword) &&
                      loginPassword == "password-only-test" &&
                      !loginFields.ContainsKey("email"),
                    "launcher login sends Account ID and password without an email field");
            }

            Check(LauncherService.NormalizeGateway("192.168.1.20") == "http://192.168.1.20:8190", "bare IP defaults to gateway port 8190");
            Check(LauncherService.NormalizeGateway("example.com:8290") == "http://example.com:8290", "custom gateway port preserved");
            Check(LauncherService.NormalizeGateway("https://example.com") == "https://example.com", "HTTPS gateway preserved");
            Check(LauncherService.NormalizeGateway("example.com:80") == "http://example.com", "explicit HTTP default port preserved");
            await Reject(() => { LauncherService.NormalizeGateway("example.com/path"); return Task.CompletedTask; }, "IP entry rejects paths");
            foreach (string address in new[] { "file:///C:/test", "https://user:password@example.com", "https://example.com/path", "not a url" })
                await Reject(() => { LauncherService.ParseGateway(address); return Task.CompletedTask; }, "reject invalid gateway " + address.Split(':')[0]);
            Check(!typeof(LauncherService).GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(method => method.Name.Contains("Server", StringComparison.OrdinalIgnoreCase) &&
                               (method.Name.StartsWith("Start", StringComparison.Ordinal) || method.Name.StartsWith("Stop", StringComparison.Ordinal) || method.Name.StartsWith("Install", StringComparison.Ordinal))),
                "launcher exposes no server start, stop or install method");
            foreach (string bad in new[] { "../escape.txt", "x/../../escape.txt", "C:/escape.txt", "/escape.txt", "x\\..\\escape.txt", "x:stream", "CON.txt", "dir/file. " })
                await Reject(() => { LauncherService.SafeArchivePath(root, bad); return Task.CompletedTask; }, "reject unsafe archive path " + bad);
            string zipPath = Path.Combine(root, "test.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(zip.CreateEntry("package/data/test.txt").Open());
                writer.Write("verified file");
            }
            string unpacked = Path.Combine(root, "unpacked");
            await LauncherService.ExtractAsync(zipPath, unpacked, progress, CancellationToken.None);
            Check(File.ReadAllText(Path.Combine(unpacked, "package/data/test.txt")) == "verified file", "valid ZIP extracts correctly");
            using (var cancel = new CancellationTokenSource())
            {
                cancel.Cancel();
                await Reject(() => LauncherService.ExtractAsync(zipPath, Path.Combine(root, "cancelled"), progress, cancel.Token), "cancelled extraction stops before writing files");
            }
            string evilZip = Path.Combine(root, "evil.zip");
            using (var zip = ZipFile.Open(evilZip, ZipArchiveMode.Create)) zip.CreateEntry("../escape.txt");
            await Reject(() => LauncherService.ExtractAsync(evilZip, Path.Combine(root, "evil"), progress, CancellationToken.None), "ZIP traversal rejected before extraction");
            Check(!File.Exists(Path.Combine(root, "escape.txt")), "ZIP traversal writes nothing outside staging");
            string duplicateZip = Path.Combine(root, "duplicate.zip");
            using (var zip = ZipFile.Open(duplicateZip, ZipArchiveMode.Create)) { zip.CreateEntry("a.txt"); zip.CreateEntry("A.txt"); }
            await Reject(() => LauncherService.ExtractAsync(duplicateZip, Path.Combine(root, "dupes"), progress, CancellationToken.None), "case-insensitive duplicate ZIP paths rejected");

            string old = Path.Combine(root, "old");
            string fresh = Path.Combine(root, "fresh");
            string backups = Path.Combine(root, "backups");
            Directory.CreateDirectory(old); Directory.CreateDirectory(fresh);
            File.WriteAllText(Path.Combine(old, "old.txt"), "old");
            File.WriteAllText(Path.Combine(fresh, "new.txt"), "new");
            LauncherService.InstallDirectory(fresh, old, backups);
            Check(File.Exists(Path.Combine(old, "new.txt")) && Directory.GetFiles(backups, "old.txt", SearchOption.AllDirectories).Length == 1, "installation retains previous client backup");
            await Reject(() => { LauncherService.InstallDirectory(Path.Combine(root, "missing"), old, backups); return Task.CompletedTask; }, "failed folder swap reports failure");
            Check(File.Exists(Path.Combine(old, "new.txt")), "failed folder swap rolls back original installation");

            byte[] payload = Encoding.UTF8.GetBytes("verified download contents");
            string digest = Convert.ToHexString(SHA256.HashData(payload));
            async Task ServeFixture(byte[] body, Func<string, Task> use)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                Task response = Task.Run(async () =>
                {
                    using var socket = await listener.AcceptTcpClientAsync();
                    await using var stream = socket.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, true);
                    while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                    byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header); await stream.WriteAsync(body);
                });
                try { await use($"http://127.0.0.1:{port}/file"); }
                finally { await response; listener.Stop(); }
            }
            Task DownloadFixture(string expectedDigest) => ServeFixture(payload, url => service.DownloadAsync(url, Path.Combine(root, "download.bin"), payload.Length, expectedDigest, progress, CancellationToken.None));
            await DownloadFixture(digest);
            Check(File.ReadAllBytes(Path.Combine(root, "download.bin")).SequenceEqual(payload), "download verifies expected size and SHA-256");
            await Reject(() => DownloadFixture(new string('0', 64)), "corrupt checksum blocks installation");
            string clientZip = Path.Combine(root, "client.zip");
            string revision = new string('a', 40);
            var fixture = new Dictionary<string, string>
            {
                ["game/DurangoV2.exe"] = "fixture",
                ["game/UnityPlayer.dll"] = "fixture",
                ["game/DurangoV2_Data/settings.txt"] = "fixture",
                ["game/offserver.txt"] = "account=do-not-use-this\ngateway=http://wrong:80",
                ["server/DurangoServer.csproj"] = "fixture project",
                ["server/data/terrains/test.zip"] = "fixture terrain"
            };
            using (var zip = ZipFile.Open(clientZip, ZipArchiveMode.Create))
                foreach (var (path, text) in fixture)
                {
                    using var writer = new StreamWriter(zip.CreateEntry($"ProjectDoorango-{revision}/{path}").Open());
                    writer.Write(text);
                }
            byte[] clientBytes = File.ReadAllBytes(clientZip);
            RepositoryFile[] repoFiles = fixture.Select(pair =>
            {
                byte[] bytes = Encoding.UTF8.GetBytes(pair.Value);
                byte[] blob = Encoding.ASCII.GetBytes($"blob {bytes.Length}\0").Concat(bytes).ToArray();
                return new RepositoryFile(pair.Key, bytes.Length, Convert.ToHexString(SHA1.HashData(blob)));
            }).ToArray();
            RepositorySnapshot snapshot = new(revision, "http://127.0.0.1:1/not-used-when-cached", repoFiles);
            await ServeFixture(clientBytes, url => service.InstallClientAsync(snapshot with { Url = url }, new(), progress, CancellationToken.None));
            Check(service.GameInstalled && service.InstalledVersion() == revision, "complete repository download, verify, extract and install flow");
            Check(File.ReadAllText(Path.Combine(service.Game, "offserver.txt")).Contains("account=keep-this-key"), "downloaded client config cannot replace the existing account");
            Check(Directory.GetFiles(service.BackupPath, "offserver.txt", SearchOption.AllDirectories).Length == 1, "full client installation preserves previous folder in the target-volume backup directory");
            Check(!Directory.EnumerateFileSystemEntries(service.StagingPath).Any(), "successful installation cleans staging");
            Check(!Directory.Exists(service.Server), "client installation never installs server source");
            Check(!Directory.Exists(Path.Combine(service.State, "server-runtime-v0.1.0")),
                "client installation never downloads a server runtime");
            var corrupt = snapshot with { Files = repoFiles.Select(f => f.Path == "game/DurangoV2.exe" ? f with { Sha = new string('0', 40) } : f).ToArray() };
            await Reject(() => service.InstallClientAsync(corrupt, new(), progress, CancellationToken.None), "wrong Git blob hash blocks client replacement");
            Check(service.InstalledVersion() == revision && service.GameInstalled, "failed update retains installed version and game");
            Check(!File.Exists(Path.Combine(service.DownloadCachePath, revision + ".zip")), "failed Git verification removes the cached archive");
            Check(!await service.IsOnlineAsync("http://127.0.0.1:1"), "offline status returns cleanly");
            string[] forbiddenServerMethods =
            [
                "InstallServerAsync", "EnsureRuntimeAsync", "StartServerAsync",
                "StopServerAsync", "CanStartLocal", "SupportsLauncherControl"
            ];
            var launcherMethods = typeof(LauncherService).GetMethods(
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            Check(!launcherMethods.Any(method => forbiddenServerMethods.Contains(method.Name, StringComparer.Ordinal)),
                "launcher has no server install, runtime download, build, start or stop API");
            messages.Add($"RESULT: {messages.Count} checks passed");
            File.WriteAllLines(reportPath, messages);
            return 0;
        }
        catch (Exception e)
        {
            messages.Add("FAIL " + e);
            File.WriteAllLines(reportPath, messages);
            return 1;
        }
        finally
        {
            // Recursive deletion of a Windows junction may follow or reject the
            // reparse point. Remove only the link entries first; their targets
            // remain ordinary test directories and are deleted with the root.
            foreach (string junction in new[]
                     {
                         Path.Combine(root, "junction-alias"),
                         Path.Combine(root, "junction-parent-alias")
                     })
            {
                if (Directory.Exists(junction))
                    Directory.Delete(junction, recursive: false);
            }
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    sealed class InlineProgress : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) { }
    }

    public static async Task<int> DownloadSmoke(string projectRoot, string reportPath)
    {
        string root = Path.Combine(projectRoot, ".launcher", "download-check-" + Guid.NewGuid().ToString("N"));
        var gate = new object();
        void Log(string text) { lock (gate) File.AppendAllText(reportPath, text + Environment.NewLine); }
        File.WriteAllText(reportPath, "Live ProjectDoorango download / installation check\n");
        using var service = new LauncherService(root, Log);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            var snapshot = await service.LatestSnapshotAsync(timeout.Token);
            Log($"Snapshot {snapshot.Commit}: {snapshot.Files.Count(f => f.Path.StartsWith("game/"))} client files");
            var progress = new FileProgress(Log);
            await service.InstallClientAsync(snapshot, new(), progress, timeout.Token);
            if (!service.GameInstalled || service.InstalledVersion() != snapshot.Commit) throw new Exception("Client installation did not complete");
            Log("PASS full live GitHub client archive downloaded, every client file verified, and installed in isolation");
            if (Directory.Exists(service.Server)) throw new Exception("Client download unexpectedly installed server source");
            Log("PASS only the client package is installed; server source is untouched");
            string cache = Path.Combine(projectRoot, ".launcher", "downloads");
            Directory.CreateDirectory(cache);
            File.Move(Path.Combine(service.DownloadCachePath, snapshot.Commit + ".zip"), Path.Combine(cache, snapshot.Commit + ".zip"), true);
            Log("PASS verified archive retained in launcher cache for future installs");
            return 0;
        }
        catch (Exception e) { Log("FAIL " + e); return 1; }
        finally { Directory.Delete(root, true); }
    }

    sealed class FileProgress(Action<string> log) : IProgress<TransferProgress>
    {
        DateTime last;
        public void Report(TransferProgress p)
        {
            if ((DateTime.UtcNow - last).TotalSeconds < 2) return;
            last = DateTime.UtcNow;
            log(p.Message);
        }
    }
}
