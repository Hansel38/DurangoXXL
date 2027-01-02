using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ProjectDoorango;

public record RepositoryFile(string Path, long Size, string Sha);
public record RepositorySnapshot(string Commit, string Url, RepositoryFile[] Files)
{
    public string Revision => Commit[..7];
    public long ClientSize => Files.Where(f => f.Path.StartsWith("game/", StringComparison.Ordinal)).Sum(f => f.Size);
}
public record TransferProgress(string Message, double Percent);
public record Preferences(string Gateway = "http://127.0.0.1:8190");
public sealed record LauncherAccountIdentity(string AccountId, string Email);
public sealed record LauncherAuthResult(LauncherAccountSession Session, LauncherAccountIdentity Identity);

public sealed class LauncherService : IDisposable
{
    public const string Repository = "Kappach1n0D3V/ProjectDoorango";
    readonly HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
    readonly Action<string> log;
    readonly string legacyState;
    FileStream? clientLease;
    string? leasedClientIdentity;

    public string Root { get; }
    public string? LauncherExecutablePath { get; }
    public string Game { get; private set; } = string.Empty;
    public string Server => Path.Combine(Root, "server");
    // Runtime state belongs to this launcher copy, never to the game folder or
    // the directory from which Windows happened to start the process.
    public string State { get; }
    public string ClientIdentity => GetClientIdentity(Game);
    public string ClientState => Path.Combine(State, "clients", ClientIdentity);
    public string SettingsPath => Path.Combine(ClientState, "settings.json");
    public string LogPath => Path.Combine(ClientState, "launcher.log");
    public string DownloadCachePath => Path.Combine(ClientState, "downloads");

    // Extraction and directory swaps must happen on the same volume as the game.
    // Local AppData may be on C: while the selected client is on another drive.
    // Keep these large mutable folders next to (never inside) the client directory.
    public string ClientDiskState
    {
        get
        {
            string parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Game))
                ?? throw new InvalidOperationException("Select a client folder, not a drive root.");
            return Path.Combine(parent, ".ProjectDoorangoLauncher", LauncherIdentity, ClientIdentity);
        }
    }
    public string StagingPath => Path.Combine(ClientDiskState, "staging");
    public string BackupPath => Path.Combine(ClientDiskState, "backups");
    public string LauncherIdentity
    {
        get
        {
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(State)).ToUpperInvariant();
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        }
    }
    public string AuthSessionPath
    {
        get
        {
            string path = Path.Combine(ClientState, "auth-session.v1.dat");
            MigrateLegacyAuthSession(path);
            return path;
        }
    }
    public bool GameInstalled => File.Exists(Path.Combine(Game, "DurangoV2.exe")) &&
        File.Exists(Path.Combine(Game, "UnityPlayer.dll")) && Directory.Exists(Path.Combine(Game, "DurangoV2_Data"));

    private string LegacyClientState => Path.Combine(legacyState, "client-instances", ClientIdentity);
    private string LegacySettingsPath
    {
        get
        {
            string defaultIdentity = GetClientIdentity(Path.Combine(Root, "game"));
            return string.Equals(ClientIdentity, defaultIdentity, StringComparison.Ordinal)
                ? Path.Combine(legacyState, "settings.json")
                : Path.Combine(LegacyClientState, "settings.json");
        }
    }
    private string SelectionPath => Path.Combine(State, "launcher.json");

    private sealed record LauncherInstancePreferences(string ClientDirectory);

    public static string GetLauncherInstanceDirectory(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new ArgumentException("A launcher executable path is required.", nameof(executablePath));

        string canonical = Path.GetFullPath(executablePath);
        string? executableDirectory = Path.GetDirectoryName(canonical);
        if (!string.IsNullOrWhiteSpace(executableDirectory))
            canonical = Path.Combine(ResolveDirectoryPath(executableDirectory), Path.GetFileName(canonical));
        try
        {
            FileSystemInfo? target = new FileInfo(canonical).ResolveLinkTarget(returnFinalTarget: true);
            if (target is FileInfo file) canonical = Path.GetFullPath(file.FullName);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        string identity = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(canonical.ToUpperInvariant()))).ToLowerInvariant();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            throw new InvalidOperationException("Windows Local AppData is unavailable; launcher state cannot be stored safely.");
        return Path.Combine(local, "ProjectDoorango", "launcher-instances", identity);
    }

    const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryFullProcessImageName(
        IntPtr process, int flags, StringBuilder executableName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(IntPtr handle);

    static string? TryGetProcessImagePath(Process process)
    {
        IntPtr handle;
        try { handle = OpenProcess(ProcessQueryLimitedInformation, false, process.Id); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        catch (InvalidOperationException) { return null; }

        if (handle == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(32768);
            uint length = (uint)path.Capacity;
            return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    internal bool IsGameExecutableForSelectedClient(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) ||
            !string.Equals(Path.GetFileName(executable), "DurangoV2.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        string? directory = Path.GetDirectoryName(executable);
        return !string.IsNullOrWhiteSpace(directory) &&
            string.Equals(GetClientIdentity(directory), ClientIdentity, StringComparison.Ordinal);
    }

    public bool GameRunning => !string.IsNullOrWhiteSpace(Game) && IsGameRunningForClient(Game);

    private static bool IsGameRunningForClient(string directory)
    {
        string identity = GetClientIdentity(directory);
        try
        {
            foreach (var process in Process.GetProcessesByName("DurangoV2"))
                using (process)
                {
                    string? executable = TryGetProcessImagePath(process);
                    if (string.IsNullOrWhiteSpace(executable))
                    {
                        // Do not assume an inaccessible process belongs to another
                        // client. The launcher closes after Play, so this check is
                        // the remaining protection against replacing live game files.
                        try
                        {
                            if (process.HasExited) continue;
                        }
                        catch
                        {
                            return true;
                        }
                        return true;
                    }

                    string? processDirectory = Path.GetDirectoryName(executable);
                    if (string.IsNullOrWhiteSpace(processDirectory))
                        return true;
                    if (string.Equals(GetClientIdentity(processDirectory), identity, StringComparison.Ordinal))
                        return true;
                }
        }
        catch
        {
            // If Windows prevents a reliable process inventory, prefer blocking a
            // client mutation over risking a live installation.
            return true;
        }
        return false;
    }

    private static FileStream AcquireClientLease(string identity, string clientDirectory)
    {
        string parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(clientDirectory)))
            ?? throw new InvalidOperationException("The selected client folder must be below a writable parent directory.");
        // Store the lock beside the physical client so it is shared by all
        // Windows user profiles and all launcher copies on this machine.
        // It is deliberately outside the directory being replaced by updates.
        string directory = Path.Combine(parent, ".ProjectDoorangoLauncher", "locks");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, identity + ".lock");
        try
        {
            // FileShare.None is enforced by Windows across independent processes.
            // The file may remain on disk; the exclusive open handle is the lock.
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new InvalidOperationException(
                "This Durango client folder is already open in another ProjectDoorango launcher. Close that launcher, or select a different client folder for each simultaneous instance.",
                error);
        }
    }

    public LauncherService(
        string root, Action<string> log, string? clientDirectory = null,
        string? instanceDirectory = null, string? launcherExecutablePath = null)
    {
        Root = Path.GetFullPath(root);
        LauncherExecutablePath = string.IsNullOrWhiteSpace(launcherExecutablePath)
            ? null
            : ResolveExecutablePath(launcherExecutablePath);
        legacyState = Path.Combine(Root, ".launcher");
        State = Path.GetFullPath(instanceDirectory ?? legacyState);
        this.log = log;
        Directory.CreateDirectory(State);

        string selectedClient = clientDirectory ?? LoadSelectedClientDirectory() ?? Path.Combine(Root, "game");
        SetClientDirectoryCore(selectedClient, persistSelection: false);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ProjectDoorango-Launcher/0.1");
    }

    private string? LoadSelectedClientDirectory()
    {
        if (!File.Exists(SelectionPath)) return null;
        try
        {
            LauncherInstancePreferences? preferences =
                JsonSerializer.Deserialize<LauncherInstancePreferences>(File.ReadAllText(SelectionPath));
            return string.IsNullOrWhiteSpace(preferences?.ClientDirectory) ? null : preferences.ClientDirectory;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void SetClientDirectory(string directory) =>
        SetClientDirectoryCore(directory, persistSelection: true);

    private void SetClientDirectoryCore(string directory, bool persistSelection)
    {
        if (!string.IsNullOrWhiteSpace(Game) && GameRunning)
            throw new InvalidOperationException("Close the selected Durango client before changing its folder.");

        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidOperationException("Select a Durango client folder.");

        string fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(directory.Trim().Trim('"')));
        string resolvedPath = ResolveDirectoryPath(fullPath);
        string resolvedRoot = Path.GetFullPath(Root);
        string resolvedServer = ResolveDirectoryPath(Server);
        string resolvedState = ResolveDirectoryPath(State);
        string clientStorage = Path.Combine(State, "clients");
        string? clientParent = Directory.GetParent(Path.TrimEndingDirectorySeparator(resolvedPath))?.FullName;
        if (string.IsNullOrWhiteSpace(clientParent))
            throw new InvalidOperationException("Select a client folder below a drive or share root, not the drive/share root itself.");

        string clientDiskStorage = Path.Combine(clientParent, ".ProjectDoorangoLauncher");
        string clientIdentity = GetClientIdentity(resolvedPath);
        string clientDiskState = Path.Combine(clientDiskStorage, LauncherIdentity, clientIdentity);

        if (string.Equals(resolvedPath, resolvedRoot, StringComparison.OrdinalIgnoreCase) ||
            IsSameOrInside(resolvedPath, Server) || IsSameOrInside(resolvedServer, resolvedPath) ||
            IsSameOrInside(resolvedState, resolvedPath) ||
            IsSameOrInside(resolvedPath, clientStorage) || IsSameOrInside(clientStorage, resolvedPath) ||
            IsSameOrInside(clientDiskState, resolvedPath) || IsSameOrInside(resolvedPath, clientDiskState) ||
            IsSameOrInside(Root, resolvedPath))
            throw new InvalidOperationException(
                "The client folder cannot contain launcher state, server files, or the project root. Choose a separate game folder.");

        if (File.Exists(fullPath))
            throw new InvalidOperationException("The selected client path is a file, not a folder.");

        bool hasExecutable = File.Exists(Path.Combine(fullPath, "DurangoV2.exe"));
        bool hasUnityPlayer = File.Exists(Path.Combine(fullPath, "UnityPlayer.dll"));
        bool hasData = Directory.Exists(Path.Combine(fullPath, "DurangoV2_Data"));
        string[] existingEntries = Directory.Exists(fullPath)
            ? Directory.EnumerateFileSystemEntries(fullPath).ToArray()
            : [];
        bool hasAnyContent = existingEntries.Length > 0;

        bool IsLauncherEntry(string entry)
        {
            if (LauncherExecutablePath == null) return false;
            try
            {
                if (File.Exists(entry))
                    return string.Equals(
                        ResolveExecutablePath(entry), LauncherExecutablePath, StringComparison.OrdinalIgnoreCase);
                if (Directory.Exists(entry))
                    return IsSameOrInside(LauncherExecutablePath, ResolveDirectoryPath(entry));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }

        bool hasOnlyLauncherArtifacts = existingEntries.All(entry =>
            IsLauncherEntry(entry) ||
            (File.Exists(entry) &&
             string.Equals(Path.GetFileName(entry), "offserver.txt", StringComparison.OrdinalIgnoreCase)));

        // Saving a gateway or account identity before the first install creates
        // offserver.txt in the empty destination. A portable launcher may also
        // intentionally live in that folder; allow it to open and use an existing
        // client, but InstallClientAsync will block any whole-folder replacement.
        if (hasAnyContent && !(hasExecutable && hasUnityPlayer && hasData) && !hasOnlyLauncherArtifacts)
            throw new InvalidOperationException(
                "The selected folder is not a complete Durango client. Select a folder containing DurangoV2.exe, UnityPlayer.dll, and DurangoV2_Data, or an empty folder optionally containing offserver.txt and this launcher.");

        string identity = GetClientIdentity(fullPath);
        if (IsGameRunningForClient(fullPath))
            throw new InvalidOperationException(
                "A Durango process is running or Windows could not verify its installation path. Close the running game before opening or modifying this client folder.");

        FileStream? nextLease = null;
        if (!string.Equals(identity, leasedClientIdentity, StringComparison.Ordinal))
            nextLease = AcquireClientLease(identity, fullPath);

        try
        {
            Directory.CreateDirectory(fullPath);
            Directory.CreateDirectory(Path.Combine(State, "clients", identity));
        }
        catch
        {
            nextLease?.Dispose();
            throw;
        }

        FileStream? previousLease = null;
        if (nextLease != null)
        {
            previousLease = clientLease;
            clientLease = nextLease;
            leasedClientIdentity = identity;
        }

        // Work against the resolved physical directory, not a junction/symlink
        // alias such as the repository's game/ -> client/ link. Replacing the
        // alias during an update would detach it and leave the actual client
        // directory untouched.
        Game = Path.GetFullPath(resolvedPath);
        previousLease?.Dispose();

        if (persistSelection)
            AtomicWrite(SelectionPath, JsonSerializer.Serialize(new LauncherInstancePreferences(Game)));
    }

    private string? LegacyAuthSessionPath
    {
        get
        {
            string localRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectDoorango");
            string defaultIdentity = GetClientIdentity(Path.Combine(Root, "game"));
            if (!string.Equals(ClientIdentity, defaultIdentity, StringComparison.Ordinal))
                return Path.Combine(localRoot, "instances", ClientIdentity, "auth-session.v1.dat");

            // The old global default session belonged to the repository's original
            // game/ folder. Never import it into an unrelated portable install or
            // into an isolated regression-test directory.
            bool isProjectCheckout =
                File.Exists(Path.Combine(Root, "launcher", "ProjectDoorango.Launcher.csproj")) &&
                File.Exists(Path.Combine(Root, "server", "DurangoServer.csproj"));
            return isProjectCheckout ? Path.Combine(localRoot, "auth-session.v1.dat") : null;
        }
    }

    private void MigrateLegacyAuthSession(string target)
    {
        string marker = target + ".legacy-migrated";
        if (File.Exists(target) || File.Exists(marker)) return;
        string? legacy = LegacyAuthSessionPath;
        if (legacy == null || !File.Exists(legacy)) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temporary = target + "." + Guid.NewGuid().ToString("N") + ".migration";
            try
            {
                File.Copy(legacy, temporary, overwrite: false);
                File.Move(temporary, target, overwrite: false);
                AtomicWrite(marker, "1");
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            log("Migrated the encrypted login session into this launcher instance.");
        }
        catch (IOException error)
        {
            if (!File.Exists(target)) log("Could not migrate the previous encrypted login session: " + error.Message);
        }
        catch (UnauthorizedAccessException error)
        {
            log("Could not migrate the previous encrypted login session: " + error.Message);
        }
    }

    private static bool IsSameOrInside(string path, string parent)
    {
        string candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        return string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase) ||
            candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveExecutablePath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
            fullPath = Path.Combine(ResolveDirectoryPath(directory), Path.GetFileName(fullPath));
        try
        {
            FileSystemInfo? target = new FileInfo(fullPath).ResolveLinkTarget(returnFinalTarget: true);
            if (target is FileInfo file) fullPath = Path.GetFullPath(file.FullName);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return Path.GetFullPath(fullPath);
    }

    private static string ResolveDirectoryPath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root)) return fullPath;

        // Resolve every existing path component, not only the final directory.
        // A client can be reached through a junction in one of its parent folders;
        // those aliases must get the same lock and state identity as the real path.
        string current = Path.GetFullPath(root);
        string relative = fullPath[root.Length..];
        foreach (string part in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                if (!Directory.Exists(current)) continue;
                FileSystemInfo? target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                if (target is DirectoryInfo directory)
                    current = Path.GetFullPath(directory.FullName);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return Path.GetFullPath(current);
    }

    private static string GetClientIdentity(string directory)
    {
        string canonical = ResolveDirectoryPath(directory);
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(canonical)).ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    public Preferences LoadPreferences()
    {
        Preferences prefs = new();
        string path = File.Exists(SettingsPath) ? SettingsPath : LegacySettingsPath;
        if (File.Exists(path))
            try
            {
                prefs = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path)) ?? prefs;
                if (!string.Equals(path, SettingsPath, StringComparison.OrdinalIgnoreCase))
                    AtomicWrite(SettingsPath, JsonSerializer.Serialize(prefs));
            }
            catch (JsonException) { log("Saved launcher settings could not be read. Using defaults."); }
        string config = Path.Combine(Game, "offserver.txt");
        if (File.Exists(config))
            foreach (string line in File.ReadLines(config))
                if (line.TrimStart().StartsWith("gateway=", StringComparison.OrdinalIgnoreCase))
                {
                    prefs = prefs with { Gateway = line[(line.IndexOf('=') + 1)..].Trim() };
                    break;
                }
        return prefs;
    }

    public static string NormalizeGateway(string address)
    {
        address = address.Trim();
        if (!address.Contains("://"))
        {
            var uri = ParseGateway("http://" + address);
            address = new UriBuilder(uri) { Port = uri.IsDefaultPort && !address.EndsWith(":80") ? 8190 : uri.Port }.Uri.GetLeftPart(UriPartial.Authority);
        }
        return ParseGateway(address).GetLeftPart(UriPartial.Authority);
    }

    public static Uri ParseGateway(string gateway)
    {
        if (!Uri.TryCreate(gateway.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") || uri.UserInfo.Length > 0 ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath != "/")
            throw new InvalidOperationException("Enter a server address such as http://127.0.0.1:8190, without a path or login details.");
        return uri;
    }

    public void SavePreferences(Preferences prefs)
    {
        if (GameRunning)
            throw new InvalidOperationException("Close Durango before changing the selected client's connection settings.");

        string gateway = ParseGateway(prefs.Gateway).GetLeftPart(UriPartial.Authority);
        Directory.CreateDirectory(Game);
        string config = Path.Combine(Game, "offserver.txt");
        string original = File.Exists(config) ? File.ReadAllText(config) : "# ProjectDoorango connection\nname=ProjectDoorango\n";
        AtomicWrite(config, UpdateGateway(original, gateway));
        AtomicWrite(SettingsPath, JsonSerializer.Serialize(prefs with { Gateway = gateway }));
    }

    public string ReadAccountKey()
    {
        string config = Path.Combine(Game, "offserver.txt");
        if (!File.Exists(config)) return string.Empty;

        foreach (string line in File.ReadLines(config))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("account=", StringComparison.OrdinalIgnoreCase)) continue;
            string key = trimmed[(trimmed.IndexOf('=') + 1)..].Trim();
            AccountProfileStore.ValidateAccountKey(key, allowEmpty: true);
            return key;
        }
        return string.Empty;
    }

    /// <summary>
    /// Applies the selected identity to the client config. The game must be closed:
    /// the client reads this value during startup and all launches share this game folder.
    /// </summary>
    public async Task<LauncherAuthResult> RegisterAccountAsync(
        string gateway, string accountId, string email, string password,
        string legacyAccountKey, CancellationToken token)
    {
        EnsureSecureAccountGateway(gateway);
        var fields = new Dictionary<string, string>
        {
            ["account_id"] = accountId,
            ["email"] = email,
            ["password"] = password
        };
        if (!string.IsNullOrWhiteSpace(legacyAccountKey))
            fields["legacy_account_key"] = legacyAccountKey;

        var result = await SendAuthRequestAsync(
            gateway, System.Net.Http.HttpMethod.Post, "auth/register", fields, null, token);
        EnsureAuthSuccess(result.Status, result.Body);
        using var json = JsonDocument.Parse(result.Body);
        return ParseAuthSession(gateway, json.RootElement);
    }

    public async Task<LauncherAuthResult> LoginAccountAsync(
        string gateway, string accountId, string password, CancellationToken token)
    {
        EnsureSecureAccountGateway(gateway);
        var fields = new Dictionary<string, string>
        {
            ["account_id"] = accountId,
            ["password"] = password
        };
        var result = await SendAuthRequestAsync(
            gateway, System.Net.Http.HttpMethod.Post, "auth/login", fields, null, token);
        EnsureAuthSuccess(result.Status, result.Body);
        using var json = JsonDocument.Parse(result.Body);
        return ParseAuthSession(gateway, json.RootElement);
    }

    public async Task<LauncherAccountIdentity?> GetAccountIdentityAsync(
        LauncherAccountSession session, CancellationToken token = default)
    {
        EnsureSecureAccountGateway(session.Gateway);
        var result = await SendAuthRequestAsync(
            session.Gateway, System.Net.Http.HttpMethod.Get, "auth/me", null, session.SessionToken, token);
        if (result.Status == System.Net.HttpStatusCode.Unauthorized) return null;
        EnsureAuthSuccess(result.Status, result.Body);
        using var json = JsonDocument.Parse(result.Body);
        string accountId = json.RootElement.GetProperty("account_id").GetString() ?? "";
        string email = json.RootElement.GetProperty("email").GetString() ?? "";
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(email))
            throw new InvalidOperationException("The server returned an invalid account identity.");
        return new LauncherAccountIdentity(accountId, email);
    }

    public async Task LogoutAccountAsync(LauncherAccountSession session, CancellationToken token = default)
    {
        EnsureSecureAccountGateway(session.Gateway);
        var result = await SendAuthRequestAsync(
            session.Gateway, System.Net.Http.HttpMethod.Post, "auth/logout",
            new Dictionary<string, string>(), session.SessionToken, token);
        if (result.Status == System.Net.HttpStatusCode.Unauthorized) return;
        EnsureAuthSuccess(result.Status, result.Body);
    }

    private async Task<(System.Net.HttpStatusCode Status, string Body)> SendAuthRequestAsync(
        string gateway, System.Net.Http.HttpMethod method, string path,
        Dictionary<string, string>? fields, string? bearerToken, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var request = new HttpRequestMessage(method, new Uri(ParseGateway(gateway), path));
        if (fields != null) request.Content = new FormUrlEncodedContent(fields);
        if (!string.IsNullOrWhiteSpace(bearerToken))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
        string body = await response.Content.ReadAsStringAsync(timeout.Token);
        return (response.StatusCode, body);
    }

    private static LauncherAuthResult ParseAuthSession(string gateway, JsonElement root)
    {
        string accountId = root.GetProperty("account_id").GetString() ?? "";
        string email = root.GetProperty("email").GetString() ?? "";
        string sessionToken = root.GetProperty("session_token").GetString() ?? "";
        string gameAccountKey = root.GetProperty("game_account_key").GetString() ?? "";
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(email) ||
            sessionToken.Length != 64 || gameAccountKey.Length != 64 ||
            !sessionToken.All(Uri.IsHexDigit) || !gameAccountKey.All(Uri.IsHexDigit))
            throw new InvalidOperationException("The server returned an invalid login session.");
        return new LauncherAuthResult(
            new LauncherAccountSession(NormalizeGateway(gateway), sessionToken, gameAccountKey),
            new LauncherAccountIdentity(accountId, email));
    }

    private static void EnsureAuthSuccess(System.Net.HttpStatusCode status, string body)
    {
        if ((int)status >= 200 && (int)status < 300) return;
        string? message = null;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("message", out var value))
                message = value.GetString();
        }
        catch (JsonException) { }
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(message)
            ? $"Account server returned HTTP {(int)status}."
            : message);
    }

    public static void EnsureSecureAccountGateway(string gateway)
    {
        Uri uri = ParseGateway(gateway);
        if (uri.Scheme != "https" && !uri.IsLoopback)
            throw new InvalidOperationException(
                "Account credentials may only be sent over HTTPS. Use HTTPS for a remote server; HTTP is allowed only for localhost testing.");
    }

    public void SaveAccountKey(string accountKey)
    {
        if (GameRunning)
            throw new InvalidOperationException("Close Durango before switching or logging out of an account.");

        AccountProfileStore.ValidateAccountKey(accountKey, allowEmpty: true);
        Directory.CreateDirectory(Game);
        string config = Path.Combine(Game, "offserver.txt");
        string original = File.Exists(config)
            ? File.ReadAllText(config)
            : "# ProjectDoorango connection\nname=ProjectDoorango\n";
        AtomicWrite(config, UpdateAccountKey(original, accountKey));
    }

    public static string UpdateAccountKey(string content, string accountKey)
    {
        AccountProfileStore.ValidateAccountKey(accountKey, allowEmpty: true);
        var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
        lines.RemoveAll(line => line.TrimStart().StartsWith("account=", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(accountKey)) lines.Add("account=" + accountKey);
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    public static string UpdateGateway(string content, string gateway)
    {
        ParseGateway(gateway);
        var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
        lines.RemoveAll(l => l.TrimStart().StartsWith("gateway=", StringComparison.OrdinalIgnoreCase));
        lines.Add("gateway=" + gateway.TrimEnd('/'));
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    static void AtomicWrite(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            File.Move(temporary, path, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public string InstalledVersion()
    {
        string path = Path.Combine(ClientState, "client-version.txt");
        if (!File.Exists(path)) path = Path.Combine(LegacyClientState, "client-version.txt");
        return GameInstalled ? (File.Exists(path) ? File.ReadAllText(path).Trim() : "Existing installation") : "Not installed";
    }

    public async Task<bool> IsOnlineAsync(string gateway, CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var response = await http.GetAsync(new Uri(ParseGateway(gateway), "knock"), timeout.Token);
            if (!response.IsSuccessStatusCode) return false;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            return json.RootElement.TryGetProperty("server_version", out _);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException) { return false; }
    }

    async Task<JsonDocument> GetJsonAsync(string url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var response = await http.GetAsync(url, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub returned {(int)response.StatusCode}. Check your connection or try again later (API limits may apply).");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
    }

    public async Task<RepositorySnapshot> LatestSnapshotAsync(CancellationToken token)
    {
        using var commit = await GetJsonAsync($"https://api.github.com/repos/{Repository}/commits/main", token);
        string sha = commit.RootElement.GetProperty("sha").GetString()!;
        string treeSha = commit.RootElement.GetProperty("commit").GetProperty("tree").GetProperty("sha").GetString()!;
        if (sha.Length != 40 || !sha.All(Uri.IsHexDigit) || treeSha.Length != 40 || !treeSha.All(Uri.IsHexDigit))
            throw new IOException("Invalid repository revision.");
        using var tree = await GetJsonAsync($"https://api.github.com/repos/{Repository}/git/trees/{treeSha}?recursive=1", token);
        if (tree.RootElement.GetProperty("truncated").GetBoolean())
            throw new IOException("GitHub returned an incomplete file list. Please try again later.");
        var files = new List<RepositoryFile>();
        foreach (var entry in tree.RootElement.GetProperty("tree").EnumerateArray())
        {
            string path = entry.GetProperty("path").GetString()!;
            if (entry.GetProperty("type").GetString() != "blob" ||
                !(path.StartsWith("game/", StringComparison.Ordinal) || path.StartsWith("server/", StringComparison.Ordinal))) continue;
            if (entry.GetProperty("mode").GetString() is not ("100644" or "100755"))
                throw new IOException("Repository contains unsupported file links.");
            string blob = entry.GetProperty("sha").GetString()!;
            if (blob.Length != 40 || !blob.All(Uri.IsHexDigit)) throw new IOException("Invalid repository file hash.");
            files.Add(new(path, entry.GetProperty("size").GetInt64(), blob));
        }
        if (!files.Any(f => f.Path == "game/DurangoV2.exe") || !files.Any(f => f.Path == "server/DurangoServer.csproj"))
            throw new IOException("ProjectDoorango does not contain both the client and server files.");
        return new(sha, $"https://codeload.github.com/{Repository}/zip/{sha}", files.ToArray());
    }

    public async Task DownloadAsync(string url, string path, long expectedSize, string? digest,
        IProgress<TransferProgress> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromHours(2));
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        long total = expectedSize > 0 ? expectedSize : response.Content.Headers.ContentLength ?? 0;
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (total > 0 && drive.AvailableFreeSpace < total + 256L * 1024 * 1024)
            throw new IOException("Not enough free disk space for this download.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true);
        byte[] buffer = new byte[131072];
        long received = 0;
        var watch = Stopwatch.StartNew();
        long lastReport = -1000;
        while (true)
        {
            using var stalled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            stalled.CancelAfter(TimeSpan.FromSeconds(45));
            int count = await input.ReadAsync(buffer, stalled.Token);
            if (count == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
            hash.AppendData(buffer, 0, count);
            received += count;
            if (total > 0 && received > total) throw new IOException("Download exceeded its published size.");
            if (watch.ElapsedMilliseconds - lastReport > 150)
            {
                lastReport = watch.ElapsedMilliseconds;
                double rate = received / Math.Max(1, watch.Elapsed.TotalSeconds);
                string amount = total > 0 ? $"{received / 1048576d:F1} / {total / 1048576d:F1} MB" : $"{received / 1048576d:F1} MB";
                progress.Report(new($"Downloading · {amount} · {rate / 1048576d:F1} MB/s", total > 0 ? received * 75d / total : -1));
            }
        }
        if (expectedSize > 0 && received != expectedSize) throw new IOException("The download is incomplete. Please retry.");
        string actual = Convert.ToHexString(hash.GetHashAndReset());
        if (digest != null && !actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new IOException("SHA-256 verification failed. Your installation has not been changed.");
        progress.Report(new(digest == null ? "Download complete" : "SHA-256 verified", 76));
    }

    public static async Task ExtractAsync(string archivePath, string destination, IProgress<TransferProgress> progress, CancellationToken token, string? entryPrefix = null)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > 60000) throw new IOException("Archive contains too many files.");
        var selected = archive.Entries.Where(e => entryPrefix == null || e.FullName.StartsWith(entryPrefix, StringComparison.Ordinal)).ToArray();
        long size = selected.Sum(e => e.Length);
        if (size > 20L * 1024 * 1024 * 1024) throw new IOException("Archive expands beyond the installation limit.");
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(destination))!).AvailableFreeSpace < size + 256L * 1024 * 1024)
            throw new IOException("Not enough free disk space to unpack this download.");
        Directory.CreateDirectory(destination);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            string target = SafeArchivePath(destination, entry.FullName);
            if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000) throw new IOException("Archive links are not supported.");
            if (!names.Add(target)) throw new IOException("Archive contains duplicate file paths.");
        }
        long done = 0;
        foreach (var entry in selected)
        {
            token.ThrowIfCancellationRequested();
            string target = SafeArchivePath(destination, entry.FullName);
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = entry.Open();
            await using var output = File.Create(target);
            await input.CopyToAsync(output, token);
            done += entry.Length;
            progress.Report(new("Unpacking · " + entry.Name, 76 + (size == 0 ? 0 : 22d * done / size)));
        }
    }

    public static string SafeArchivePath(string root, string name)
    {
        string normalized = name.Replace('\\', '/');
        foreach (string part in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string stem = part.Split('.')[0].ToUpperInvariant();
            if (part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                part.EndsWith(' ') || part.EndsWith('.') || stem is "CON" or "PRN" or "AUX" or "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
                throw new IOException("Archive contains an unsafe path.");
        }
        string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string path = Path.GetFullPath(Path.Combine(prefix, normalized));
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("Archive path escapes its installation folder.");
        return path;
    }

    public async Task InstallClientAsync(RepositorySnapshot snapshot, Preferences prefs, IProgress<TransferProgress> progress, CancellationToken token)
    {
        if (LauncherExecutablePath != null && IsSameOrInside(LauncherExecutablePath, Game))
            throw new InvalidOperationException(
                "The launcher EXE is inside this client folder. Move the launcher outside the client folder before installing or updating, because the update replaces the entire folder. Playing the already-installed client is still supported.");

        if (GameRunning) throw new InvalidOperationException("Close the game before installing client files.");
        string job = NewJob();
        try
        {
            string stagedGame = await PrepareClientPackageAsync(snapshot, job, progress, token);
            if (!File.Exists(Path.Combine(stagedGame, "DurangoV2.exe"))) throw new IOException("Client archive is missing the game executable.");
            if (!File.Exists(Path.Combine(stagedGame, "UnityPlayer.dll")) || !Directory.Exists(Path.Combine(stagedGame, "DurangoV2_Data")))
                throw new IOException("The client archive is missing required Unity files.");
            token.ThrowIfCancellationRequested();
            if (GameRunning) throw new InvalidOperationException("Close the game before replacing its files.");
            string config = Path.Combine(Game, "offserver.txt");
            string preserved = File.Exists(config) ? File.ReadAllText(config) : "name=ProjectDoorango\n";
            File.WriteAllText(Path.Combine(stagedGame, "offserver.txt"), UpdateGateway(preserved, prefs.Gateway));
            InstallDirectory(stagedGame, Game, BackupPath);
            AtomicWrite(Path.Combine(ClientState, "client-version.txt"), snapshot.Commit);
            log("ProjectDoorango client @ " + snapshot.Revision + " installed. Previous installation retained in backups.");
            progress.Report(new("Client ready", 100));
        }
        finally { DeleteJob(job); }
    }

    public static void InstallDirectory(string source, string target, string backupRoot)
    {
        Directory.CreateDirectory(backupRoot);
        string backup = Path.Combine(backupRoot, "game-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
        bool previous = Directory.Exists(target);
        if (previous) Directory.Move(target, backup);
        try { Directory.Move(source, target); }
        catch { if (previous) Directory.Move(backup, target); throw; }
    }

    async Task<string> PrepareClientPackageAsync(RepositorySnapshot snapshot, string job,
        IProgress<TransferProgress> progress, CancellationToken token)
    {
        if (snapshot.Commit.Length != 40 || !snapshot.Commit.All(Uri.IsHexDigit)) throw new IOException("Invalid commit identifier.");
        string cache = DownloadCachePath;
        Directory.CreateDirectory(cache);
        string zip = Path.Combine(cache, snapshot.Commit + ".zip");
        if (!File.Exists(zip))
        {
            string partial = Path.Combine(job, "repository.zip");
            await DownloadAsync(snapshot.Url, partial, 0, null, progress, token);
            File.Move(partial, zip, true);
        }
        else log("Reusing downloaded ProjectDoorango archive @ " + snapshot.Revision);
        string unpacked = Path.Combine(job, "unpacked");
        const string clientFolder = "game";
        string package = "ProjectDoorango-" + snapshot.Commit + "/" + clientFolder + "/";
        string staged = Path.Combine(unpacked, "ProjectDoorango-" + snapshot.Commit, clientFolder);
        try
        {
            await Task.Run(() => ExtractAsync(zip, unpacked, progress, token, package), token);
            await Task.Run(() => VerifyClientFilesAsync(staged, snapshot.Files, progress, token), token);
        }
        catch (InvalidDataException) { File.Delete(zip); throw; }
        return staged;
    }

    static async Task VerifyClientFilesAsync(string directory, RepositoryFile[] files,
        IProgress<TransferProgress> progress, CancellationToken token)
    {
        const string folder = "game";
        var expected = files.Where(f => f.Path.StartsWith(folder + "/", StringComparison.Ordinal)).ToArray();
        if (expected.Length == 0 || !Directory.Exists(directory)) throw new InvalidDataException("Archive is missing the requested package.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int completed = 0;
        foreach (var file in expected)
        {
            token.ThrowIfCancellationRequested();
            string path = SafeArchivePath(directory, file.Path[(folder.Length + 1)..]);
            if (!names.Add(path) || !File.Exists(path) || new FileInfo(path).Length != file.Size)
                throw new InvalidDataException("Downloaded file is missing or has the wrong size: " + file.Path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            hash.AppendData(System.Text.Encoding.ASCII.GetBytes($"blob {file.Size}\0"));
            await using var input = File.OpenRead(path);
            byte[] buffer = new byte[131072];
            int read;
            while ((read = await input.ReadAsync(buffer, token)) != 0) hash.AppendData(buffer, 0, read);
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("File does not match the selected GitHub commit: " + file.Path);
            completed++;
            if (completed % 25 == 0 || completed == expected.Length)
                progress.Report(new($"Verifying ProjectDoorango files · {completed} / {expected.Length}", 98));
        }
        if (Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any(p => !names.Contains(Path.GetFullPath(p))))
            throw new InvalidDataException("Archive contains files absent from the selected GitHub commit.");
    }

    string NewJob()
    {
        string job = Path.Combine(StagingPath, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(job);
        return job;
    }
    void DeleteJob(string job)
    {
        string prefix = Path.GetFullPath(StagingPath) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(job).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid staging path.");
        try { Directory.Delete(job, true); }
        catch (IOException) { log("Temporary download files remain in " + job); }
    }

    public void LaunchGame()
    {
        if (!GameInstalled) throw new InvalidOperationException("Download the game client first.");
        if (GameRunning) throw new InvalidOperationException("The game is already running.");
        Process.Start(new ProcessStartInfo(Path.Combine(Game, "DurangoV2.exe")) { WorkingDirectory = Game, UseShellExecute = true });
        log("Game launched.");
    }

    public void Dispose()
    {
        clientLease?.Dispose();
        clientLease = null;
        leasedClientIdentity = null;
        http.Dispose();
    }
}

