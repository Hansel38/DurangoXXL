using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ProjectDoorango;

/// <summary>
/// The launcher persists only a revocable server session token and the game bearer
/// key required by offserver.txt. Account passwords are never saved on the PC.
/// DPAPI limits this cache to the current Windows user.
/// </summary>
public sealed record LauncherAccountSession(
    string Gateway,
    string SessionToken,
    string GameAccountKey);

public sealed class LauncherAuthSessionStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ProjectDoorango.AuthSession.v1");
    private readonly string path;

    public LauncherAuthSessionStore(string? storagePath = null)
    {
        path = storagePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ProjectDoorango",
            "auth-session.v1.dat");
    }

    public LauncherAccountSession? Load()
    {
        if (!File.Exists(path)) return null;

        byte[] encrypted = File.ReadAllBytes(path);
        byte[] plaintext;
        try
        {
            plaintext = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException error)
        {
            CryptographicOperations.ZeroMemory(encrypted);
            throw new InvalidOperationException(
                "The saved login session cannot be decrypted for this Windows user. The file was not changed.",
                error);
        }

        try
        {
            LauncherAccountSession? session = JsonSerializer.Deserialize<LauncherAccountSession>(plaintext);
            if (session == null ||
                string.IsNullOrWhiteSpace(session.Gateway) ||
                !IsSecret(session.SessionToken) ||
                !IsSecret(session.GameAccountKey))
                throw new InvalidDataException("The saved login session is incomplete.");
            LauncherService.ParseGateway(session.Gateway);
            return session;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                "The saved login session is damaged or invalid. The file was not overwritten.",
                error);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    public void Save(LauncherAccountSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        LauncherService.ParseGateway(session.Gateway);
        if (!IsSecret(session.SessionToken) ||
            !IsSecret(session.GameAccountKey))
            throw new InvalidOperationException("The server returned an invalid login session.");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(session);
        byte[]? encrypted = null;
        try
        {
            encrypted = ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, encrypted);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted != null) CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    public void Clear()
    {
        if (!File.Exists(path)) return;
        string temporary = path + ".delete";
        File.Move(path, temporary, overwrite: true);
        File.Delete(temporary);
    }

    private static bool IsSecret(string value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
