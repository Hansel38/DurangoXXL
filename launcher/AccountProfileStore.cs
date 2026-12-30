using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ProjectDoorango;

public sealed record AccountProfile(
    string Id,
    string Name,
    string AccountKey,
    bool IsDeviceIdentity,
    DateTime CreatedUtc);

internal sealed class AccountProfileVault
{
    public AccountProfileVault() { }

    public int Version { get; set; } = 1;
    public string? ActiveProfileId { get; set; }
    public List<AccountProfile> Profiles { get; set; } = new();
}

/// <summary>
/// Stores local Durango account identities. The account key is a bearer identity
/// understood by the game/server; it is not a username/password credential.
/// The vault is protected for the current Windows user with DPAPI.
/// </summary>
public sealed class AccountProfileStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ProjectDoorango.AccountProfiles.v1");
    private readonly string path;
    private AccountProfileVault vault = new();

    public AccountProfileStore(string? storagePath = null)
    {
        path = storagePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ProjectDoorango",
            "account-profiles.v1.dat");
        Load();
    }

    public IReadOnlyList<AccountProfile> Profiles => vault.Profiles.ToArray();

    public AccountProfile? ActiveProfile =>
        vault.Profiles.FirstOrDefault(p => string.Equals(p.Id, vault.ActiveProfileId, StringComparison.Ordinal));

    /// <summary>
    /// Imports the currently configured identity on first use, without replacing
    /// an existing vault or reviving a profile after the user explicitly logged out.
    /// </summary>
    public void InitializeFromConfig(string? configuredAccountKey)
    {
        configuredAccountKey ??= string.Empty;
        ValidateAccountKey(configuredAccountKey, allowEmpty: true);

        if (!File.Exists(path))
        {
            AccountProfile initial = string.IsNullOrEmpty(configuredAccountKey)
                ? NewProfile("This device", GenerateAccountKey(), isDeviceIdentity: true)
                : NewProfile("Existing account", configuredAccountKey, isDeviceIdentity: false);
            vault.Profiles.Add(initial);
            vault.ActiveProfileId = initial.Id;
            Save();
            return;
        }

        // A null active profile is an intentional signed-out state.
        AccountProfile? activeProfile = ActiveProfile;
        if (activeProfile == null) return;

        if (string.IsNullOrEmpty(configuredAccountKey))
        {
            AccountProfile active = activeProfile;
            if (string.IsNullOrEmpty(active.AccountKey))
            {
                // Migrate older empty "This device" profiles to a real server identity.
                int activeIndex = vault.Profiles.FindIndex(p =>
                    string.Equals(p.Id, active.Id, StringComparison.Ordinal));
                vault.Profiles[activeIndex] = active with { AccountKey = GenerateAccountKey(), IsDeviceIdentity = true };
                Save();
                return;
            }

            AccountProfile? device = vault.Profiles.FirstOrDefault(p => p.IsDeviceIdentity);
            bool changed = false;
            if (device == null)
            {
                device = NewProfile("This device", GenerateAccountKey(), isDeviceIdentity: true);
                vault.Profiles.Add(device);
                changed = true;
            }
            else if (string.IsNullOrEmpty(device.AccountKey))
            {
                int deviceIndex = vault.Profiles.FindIndex(p =>
                    string.Equals(p.Id, device.Id, StringComparison.Ordinal));
                device = device with { AccountKey = GenerateAccountKey() };
                vault.Profiles[deviceIndex] = device;
                changed = true;
            }

            if (!string.Equals(vault.ActiveProfileId, device.Id, StringComparison.Ordinal))
            {
                vault.ActiveProfileId = device.Id;
                changed = true;
            }
            if (changed) Save();
            return;
        }

        AccountProfile? matching = vault.Profiles.FirstOrDefault(p =>
            string.Equals(p.AccountKey, configuredAccountKey, StringComparison.Ordinal));

        if (matching == null)
        {
            matching = NewProfile(NextImportedName(), configuredAccountKey, isDeviceIdentity: false);
            vault.Profiles.Add(matching);
        }

        if (!string.Equals(vault.ActiveProfileId, matching.Id, StringComparison.Ordinal))
        {
            vault.ActiveProfileId = matching.Id;
            Save();
        }
    }

    public AccountProfile Create(string name)
    {
        string normalized = (name ?? string.Empty).Trim();
        if (normalized.Length is < 1 or > 40 || normalized.Any(char.IsControl))
            throw new InvalidOperationException("Account profile name must contain 1–40 printable characters.");

        if (vault.Profiles.Any(p => string.Equals(p.Name, normalized, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("A profile with that name already exists.");

        string key = GenerateAccountKey();
        AccountProfile profile = NewProfile(normalized, key, isDeviceIdentity: false);
        vault.Profiles.Add(profile);
        Save();
        return profile;
    }

    public void Activate(string profileId)
    {
        AccountProfile? profile = vault.Profiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.Ordinal));
        if (profile == null) throw new InvalidOperationException("Select an existing account profile.");
        vault.ActiveProfileId = profile.Id;
        Save();
    }

    public void Logout()
    {
        vault.ActiveProfileId = null;
        Save();
    }

    public static void ValidateAccountKey(string? key, bool allowEmpty)
    {
        if (string.IsNullOrEmpty(key))
        {
            if (allowEmpty) return;
            throw new InvalidOperationException("Account key cannot be empty.");
        }

        if (key.Length > 128 || key.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_'))
            throw new InvalidOperationException("Account key contains unsupported characters.");
    }

    private static string GenerateAccountKey() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private string NextImportedName()
    {
        const string first = "Imported account";
        if (!vault.Profiles.Any(p => string.Equals(p.Name, first, StringComparison.OrdinalIgnoreCase)))
            return first;

        for (int i = 2; i < 10000; i++)
        {
            string candidate = first + " " + i;
            if (!vault.Profiles.Any(p => string.Equals(p.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }
        throw new InvalidOperationException("Too many imported account profiles.");
    }

    private static AccountProfile NewProfile(string name, string accountKey, bool isDeviceIdentity) =>
        new(Guid.NewGuid().ToString("N"), name, accountKey, isDeviceIdentity, DateTime.UtcNow);

    private void Load()
    {
        if (!File.Exists(path))
        {
            vault = new AccountProfileVault();
            return;
        }

        byte[] encrypted = File.ReadAllBytes(path);
        byte[] plaintext;
        try
        {
            plaintext = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException e)
        {
            throw new InvalidOperationException(
                "The saved account vault cannot be decrypted for this Windows user. Keep the vault file; do not delete it. Sign in to the original Windows profile to recover these account profiles.", e);
        }

        try
        {
            vault = JsonSerializer.Deserialize<AccountProfileVault>(plaintext)
                    ?? throw new InvalidDataException("Account vault is empty.");
            if (vault.Version != 1 || vault.Profiles == null)
                throw new InvalidDataException("Unsupported account vault version.");

            foreach (AccountProfile profile in vault.Profiles)
            {
                if (profile == null || string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name))
                    throw new InvalidDataException("Account vault contains an invalid profile.");
                ValidateAccountKey(profile.AccountKey, allowEmpty: true);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                "The saved account vault is damaged or has an unsupported format. Keep the file for recovery; it was not overwritten.", e);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(vault);
        try
        {
            byte[] encrypted = ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
            string temporary = path + ".tmp";
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, path, overwrite: true);
            CryptographicOperations.ZeroMemory(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
