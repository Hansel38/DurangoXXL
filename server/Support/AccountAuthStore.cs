#nullable enable annotations
using System;
using System.IO;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Durango.Online;

public sealed record AccountAuthSession(
    string AccountId,
    string Email,
    string SessionToken,
    string GameAccountKey);

public sealed record AccountAuthIdentity(string AccountId, string Email);

public sealed class AccountAuthException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public AccountAuthException(HttpStatusCode statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// Server-owned account credentials and launcher sessions.
/// Passwords are stored only as salted PBKDF2-HMAC-SHA256 hashes.
/// Client game keys and launcher tokens are random bearer secrets; only their
/// SHA-256 hashes are persisted. The stable OwnerKey is server-side and keeps
/// existing character-save ownership independent from individual device logins.
/// </summary>
public sealed class AccountAuthStore
{
    public const long SessionLifetimeSeconds = 30L * 24 * 60 * 60;
    private const int PasswordIterations = 600_000;
    private const int PasswordSaltLength = 16;
    private const int PasswordHashLength = 32;
    private static readonly byte[] DummySalt = Convert.FromHexString("6E2B91647D1A8C35E44C1F9A078B2D61");

    private readonly string connectionString;

    public string DatabasePath { get; }

    public AccountAuthStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("A server-side account database path is required.", nameof(databasePath));

        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 10
        }.ToString();

        Initialize();
    }

    public AccountAuthSession Register(string accountId, string email, string password, string? legacyAccountKey)
    {
        accountId = ValidateAccountId(accountId);
        email = ValidateEmail(email);
        ValidatePassword(password);

        string ownerKey;
        if (string.IsNullOrWhiteSpace(legacyAccountKey))
        {
            ownerKey = GenerateSecret();
        }
        else
        {
            ownerKey = AccountKeys.Normalize(legacyAccountKey);
            if (ownerKey == null)
                throw new AccountAuthException(HttpStatusCode.BadRequest, "The existing game identity is invalid.");
        }

        using var connection = Open();
        if (!string.IsNullOrWhiteSpace(legacyAccountKey) && IsActiveGameAccessKey(connection, ownerKey))
        {
            throw new AccountAuthException(
                HttpStatusCode.Conflict,
                "This legacy key is still attached to an active account session. Sign out of that account before registering a different account.");
        }

        byte[] salt = RandomNumberGenerator.GetBytes(PasswordSaltLength);
        byte[] passwordHash = HashPassword(password, salt);
        using var transaction = connection.BeginTransaction();
        try
        {
            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = @"
INSERT INTO accounts (account_id, email, password_salt, password_hash, owner_key, created_utc)
VALUES ($account_id, $email, $salt, $hash, $owner_key, $created_utc);";
                insert.Parameters.AddWithValue("$account_id", accountId);
                insert.Parameters.AddWithValue("$email", email);
                insert.Parameters.Add("$salt", SqliteType.Blob).Value = salt;
                insert.Parameters.Add("$hash", SqliteType.Blob).Value = passwordHash;
                insert.Parameters.AddWithValue("$owner_key", ownerKey);
                insert.Parameters.AddWithValue("$created_utc", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                insert.ExecuteNonQuery();
            }

            AccountAuthSession session = CreateSession(connection, transaction, accountId, email);
            transaction.Commit();
            return session;
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19)
        {
            throw new AccountAuthException(HttpStatusCode.Conflict, "That account ID, email, or existing game identity is already registered.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(passwordHash);
        }
    }

    /// <summary>Login using an account ID and password; email is not required.</summary>
    public AccountAuthSession Login(string accountId, string password)
        => LoginCore(accountId, null, password);

    /// <summary>Backward-compatible login using account ID, email, and password.</summary>
    public AccountAuthSession Login(string accountId, string email, string password)
        => LoginCore(accountId, email, password);

    private AccountAuthSession LoginCore(string accountId, string? email, string password)
    {
        accountId = (accountId ?? string.Empty).Trim();
        email = email?.Trim();
        if (accountId.Length is < 3 or > 24 ||
            (email != null && email.Length is < 6 or > 254) ||
            string.IsNullOrEmpty(password) || password.Length > 128)
            throw new AccountAuthException(HttpStatusCode.Unauthorized, "Incorrect account ID or password.");

        using var connection = Open();
        string storedAccountId = null;
        string storedEmail = null;
        byte[] salt = null;
        byte[] expectedHash = null;

        using (var query = connection.CreateCommand())
        {
            query.CommandText = @"
SELECT account_id, email, password_salt, password_hash
FROM accounts
WHERE account_id = $account_id COLLATE NOCASE
  AND ($email IS NULL OR email = $email COLLATE NOCASE)
LIMIT 1;";
            query.Parameters.AddWithValue("$account_id", accountId);
            query.Parameters.AddWithValue("$email", (object?)email ?? DBNull.Value);
            using var reader = query.ExecuteReader();
            if (reader.Read())
            {
                storedAccountId = reader.GetString(0);
                storedEmail = reader.GetString(1);
                salt = (byte[])reader[2];
                expectedHash = (byte[])reader[3];
            }
        }

        if (salt == null || expectedHash == null)
        {
            byte[] dummy = HashPassword(password, DummySalt);
            CryptographicOperations.ZeroMemory(dummy);
            throw new AccountAuthException(HttpStatusCode.Unauthorized, "Incorrect account ID or password.");
        }

        byte[] actualHash = HashPassword(password, salt);
        bool valid = CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        CryptographicOperations.ZeroMemory(salt);
        CryptographicOperations.ZeroMemory(actualHash);
        CryptographicOperations.ZeroMemory(expectedHash);

        if (!valid)
            throw new AccountAuthException(HttpStatusCode.Unauthorized, "Incorrect account ID or password.");

        using var transaction = connection.BeginTransaction();
        AccountAuthSession session = CreateSession(connection, transaction, storedAccountId, storedEmail);
        transaction.Commit();
        return session;
    }

    public AccountAuthIdentity? FindSession(string sessionToken)
    {
        if (string.IsNullOrWhiteSpace(sessionToken)) return null;
        byte[] tokenHash = HashSecret(sessionToken);
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT a.account_id, a.email
FROM launcher_sessions s
JOIN accounts a ON a.account_id = s.account_id
WHERE s.session_token_hash = $token_hash
  AND s.revoked_utc IS NULL
  AND s.expires_utc > $now
LIMIT 1;";
            command.Parameters.Add("$token_hash", SqliteType.Blob).Value = tokenHash;
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            using var reader = command.ExecuteReader();
            return reader.Read() ? new AccountAuthIdentity(reader.GetString(0), reader.GetString(1)) : null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenHash);
        }
    }

    /// <summary>
    /// Resolves the one-time-per-login key supplied by the patched game into the
    /// stable server-side owner key used by existing player saves.
    /// </summary>
    public string? ResolveOwnerKey(string gameAccountKey)
    {
        if (string.IsNullOrWhiteSpace(gameAccountKey)) return null;
        byte[] keyHash = HashSecret(gameAccountKey);
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT a.owner_key
FROM launcher_sessions s
JOIN accounts a ON a.account_id = s.account_id
WHERE s.game_key_hash = $key_hash
  AND s.revoked_utc IS NULL
  AND s.expires_utc > $now
LIMIT 1;";
            command.Parameters.Add("$key_hash", SqliteType.Blob).Value = keyHash;
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return command.ExecuteScalar() as string;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyHash);
        }
    }

    public bool RevokeSession(string sessionToken)
    {
        if (string.IsNullOrWhiteSpace(sessionToken)) return false;
        byte[] tokenHash = HashSecret(sessionToken);
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
UPDATE launcher_sessions
SET revoked_utc = $now
WHERE session_token_hash = $token_hash
  AND revoked_utc IS NULL;";
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            command.Parameters.Add("$token_hash", SqliteType.Blob).Value = tokenHash;
            return command.ExecuteNonQuery() == 1;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenHash);
        }
    }

    private static AccountAuthSession CreateSession(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string accountId,
        string email)
    {
        string sessionToken = GenerateSecret();
        string gameAccountKey = GenerateSecret();
        byte[] tokenHash = HashSecret(sessionToken);
        byte[] gameKeyHash = HashSecret(gameAccountKey);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
INSERT INTO launcher_sessions
(account_id, session_token_hash, game_key_hash, created_utc, expires_utc, revoked_utc)
VALUES ($account_id, $token_hash, $game_key_hash, $created_utc, $expires_utc, NULL);";
            command.Parameters.AddWithValue("$account_id", accountId);
            command.Parameters.Add("$token_hash", SqliteType.Blob).Value = tokenHash;
            command.Parameters.Add("$game_key_hash", SqliteType.Blob).Value = gameKeyHash;
            command.Parameters.AddWithValue("$created_utc", now);
            command.Parameters.AddWithValue("$expires_utc", now + SessionLifetimeSeconds);
            command.ExecuteNonQuery();
            return new AccountAuthSession(accountId, email, sessionToken, gameAccountKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenHash);
            CryptographicOperations.ZeroMemory(gameKeyHash);
        }
    }

    private static bool IsActiveGameAccessKey(SqliteConnection connection, string candidateKey)
    {
        byte[] keyHash = HashSecret(candidateKey);
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT 1
FROM launcher_sessions
WHERE game_key_hash = $key_hash
  AND revoked_utc IS NULL
  AND expires_utc > $now
LIMIT 1;";
            command.Parameters.Add("$key_hash", SqliteType.Blob).Value = keyHash;
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return command.ExecuteScalar() != null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyHash);
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=10000; PRAGMA synchronous=FULL;";
        command.ExecuteNonQuery();
        return connection;
    }

    private void Initialize()
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
PRAGMA journal_mode=WAL;
PRAGMA synchronous=FULL;
PRAGMA foreign_keys=ON;
CREATE TABLE IF NOT EXISTS accounts (
    account_id TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
    email TEXT NOT NULL COLLATE NOCASE UNIQUE,
    password_salt BLOB NOT NULL,
    password_hash BLOB NOT NULL,
    owner_key TEXT NOT NULL UNIQUE,
    created_utc INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS launcher_sessions (
    session_id INTEGER PRIMARY KEY AUTOINCREMENT,
    account_id TEXT NOT NULL COLLATE NOCASE,
    session_token_hash BLOB NOT NULL UNIQUE,
    game_key_hash BLOB NOT NULL UNIQUE,
    created_utc INTEGER NOT NULL,
    expires_utc INTEGER NOT NULL,
    revoked_utc INTEGER NULL,
    FOREIGN KEY(account_id) REFERENCES accounts(account_id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS ix_launcher_sessions_account
ON launcher_sessions(account_id, expires_utc);";
        command.ExecuteNonQuery();
    }

    private static string ValidateAccountId(string accountId)
    {
        string value = (accountId ?? string.Empty).Trim();
        if (value.Length is < 3 or > 24 ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-' && c != '.'))
            throw new AccountAuthException(HttpStatusCode.BadRequest, "Account ID must be 3–24 characters and use only letters, numbers, dot, underscore, or hyphen.");
        return value;
    }

    private static string ValidateEmail(string email)
    {
        string value = (email ?? string.Empty).Trim();
        if (value.Length is < 6 or > 254 || value.Any(char.IsControl))
            throw new AccountAuthException(HttpStatusCode.BadRequest, "Enter a valid email address.");
        try
        {
            var parsed = new MailAddress(value);
            if (!string.Equals(parsed.Address, value, StringComparison.OrdinalIgnoreCase))
                throw new FormatException();
        }
        catch (FormatException)
        {
            throw new AccountAuthException(HttpStatusCode.BadRequest, "Enter a valid email address.");
        }
        return value.ToLowerInvariant();
    }

    private static void ValidatePassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 8 || password.Length > 128)
            throw new AccountAuthException(HttpStatusCode.BadRequest, "Password must be between 8 and 128 characters.");
    }

    private static byte[] HashPassword(string password, byte[] salt)
    {
        byte[] passwordBytes = Encoding.UTF8.GetBytes(password ?? string.Empty);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(
                passwordBytes, salt, PasswordIterations, HashAlgorithmName.SHA256, PasswordHashLength);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    private static byte[] HashSecret(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        try { return SHA256.HashData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string GenerateSecret() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
}
