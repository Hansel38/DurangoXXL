using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

internal static class Program
{
    private sealed record Migration(
        string Path,
        string BackupPath,
        string TemporaryPath,
        string UpdatedJson,
        string CharacterName,
        int Slot);

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--self-test")
                return SelfTest();
            return Run(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Migration failed: " + error.Message);
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        if (args.Length != 7 ||
            !string.Equals(args[5], "--server-stopped", StringComparison.Ordinal) ||
            (args[6] != "--preview" && args[6] != "--apply"))
        {
            throw new ArgumentException(
                "Usage: <database> <save-directory> <account-id> <anchor-slot> <anchor-name> --server-stopped --preview|--apply");
        }

        bool apply = args[6] == "--apply";
        string databasePath = Path.GetFullPath(args[0]);
        string saveDirectory = Path.GetFullPath(args[1]);
        string accountId = args[2].Trim();
        string expectedName = args[4].Trim();

        if (!File.Exists(databasePath))
            throw new FileNotFoundException("Account database was not found.", databasePath);
        if (!Directory.Exists(saveDirectory))
            throw new DirectoryNotFoundException("Player save directory was not found: " + saveDirectory);
        if (!int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out int expectedSlot) ||
            expectedSlot <= 0)
            throw new ArgumentException("Anchor slot must be a positive integer.");
        if (accountId.Length == 0 || expectedName.Length == 0)
            throw new ArgumentException("Account ID and expected character name are required.");

        EnsureServerStopped();
        string anchorPath = Path.Combine(saveDirectory, expectedSlot.ToString(CultureInfo.InvariantCulture) + ".player");
        string anchorJson = ReadFileExclusively(anchorPath);
        JsonObject anchor = ParseObject(anchorJson, anchorPath);
        int actualSlot = ReadInt(GetProperty(anchor, "player_slot"), "player_slot", anchorPath);
        string actualName = ReadCharacterName(anchor, anchorPath);
        string? oldOwnerKey = ReadOptionalString(GetProperty(anchor, "owner_key"));

        if (actualSlot != expectedSlot)
            throw new InvalidOperationException($"Anchor file has slot {actualSlot}, not the expected slot {expectedSlot}.");
        if (!string.Equals(actualName, expectedName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Anchor character is '{actualName}', not the confirmed character '{expectedName}'.");
        if (string.IsNullOrWhiteSpace(oldOwnerKey))
            throw new InvalidOperationException("The confirmed character has no owner_key. This tool only migrates an existing, identifiable owner.");

        string targetOwnerKey = ReadAccountOwnerKey(databasePath, accountId);
        string? currentOwnerAccount = FindAccountForOwnerKey(databasePath, oldOwnerKey);

        if (currentOwnerAccount != null &&
            !string.Equals(currentOwnerAccount, accountId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The old owner is already registered to account '{currentOwnerAccount}'. No save was changed.");
        }

        if (string.Equals(oldOwnerKey, targetOwnerKey, StringComparison.Ordinal))
        {
            Console.WriteLine($"Already correct: {expectedName}, slot {expectedSlot}, account {accountId}.");
            return 0;
        }

        string backupDirectory = Path.Combine(
            saveDirectory,
            "_owner-migration-backup-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));

        var migrations = new List<Migration>();
        foreach (string path in Directory.GetFiles(saveDirectory, "*.player", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            string json = ReadFileExclusively(path);
            JsonObject player = ParseObject(json, path);
            string? playerOwner = ReadOptionalString(GetProperty(player, "owner_key"));

            // Only move saves belonging to the exact same legacy owner as the explicitly
            // confirmed anchor character. Never adopt ownerless or differently owned saves.
            if (!string.Equals(playerOwner, oldOwnerKey, StringComparison.Ordinal))
                continue;

            string name = ReadCharacterName(player, path);
            int slot = ReadInt(GetProperty(player, "player_slot"), "player_slot", path);

            JsonObject before = (JsonObject)player.DeepClone();
            string ownerPropertyName = FindPropertyName(player, "owner_key")
                ?? throw new InvalidOperationException("A matching save unexpectedly lacks owner_key: " + Path.GetFileName(path));

            player[ownerPropertyName] = targetOwnerKey;

            JsonObject beforeWithoutOwner = (JsonObject)before.DeepClone();
            beforeWithoutOwner.Remove(ownerPropertyName);
            JsonObject afterWithoutOwner = (JsonObject)player.DeepClone();
            afterWithoutOwner.Remove(ownerPropertyName);

            if (!JsonNode.DeepEquals(beforeWithoutOwner, afterWithoutOwner))
                throw new InvalidOperationException("Unexpected change outside owner_key in " + Path.GetFileName(path));

            string updatedJson = player.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
            JsonObject verify = ParseObject(updatedJson, path + " (temporary)");
            string? verifyOwner = ReadOptionalString(GetProperty(verify, "owner_key"));
            if (!string.Equals(verifyOwner, targetOwnerKey, StringComparison.Ordinal))
                throw new InvalidOperationException("Could not verify updated owner in " + Path.GetFileName(path));

            string backupPath = Path.Combine(backupDirectory, Path.GetFileName(path));
            string temporaryPath = path + ".owner-migration.tmp";
            migrations.Add(new Migration(path, backupPath, temporaryPath, updatedJson, name, slot));
        }

        if (migrations.Count == 0)
            throw new InvalidOperationException("No current player saves share the confirmed character's legacy owner key.");

        if (!apply)
        {
            Console.WriteLine($"Preview only: {migrations.Count} save(s) would be transferred to account '{accountId}':");
            foreach (Migration migration in migrations)
                Console.WriteLine($"  slot {migration.Slot}: {migration.CharacterName}");
            Console.WriteLine("No files were changed. Re-run with --apply to create backups and perform the migration.");
            return 0;
        }

        Directory.CreateDirectory(backupDirectory);
        var replaced = new List<Migration>();

        try
        {
            // Preserve every original file before preparing any replacement.
            foreach (Migration migration in migrations)
            {
                if (File.Exists(migration.TemporaryPath))
                    throw new IOException("A temporary migration file already exists: " + migration.TemporaryPath);
                File.Copy(migration.Path, migration.BackupPath, overwrite: false);
                File.WriteAllText(migration.TemporaryPath, migration.UpdatedJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            foreach (Migration migration in migrations)
            {
                File.Move(migration.TemporaryPath, migration.Path, overwrite: true);
                replaced.Add(migration);
            }

            foreach (Migration migration in migrations)
            {
                JsonObject saved = ParseObject(File.ReadAllText(migration.Path), migration.Path);
                string? savedOwner = ReadOptionalString(GetProperty(saved, "owner_key"));
                if (!string.Equals(savedOwner, targetOwnerKey, StringComparison.Ordinal))
                    throw new IOException("Post-write verification failed for " + Path.GetFileName(migration.Path));
            }
        }
        catch
        {
            // Roll back any file already replaced; the original backups remain available.
            foreach (Migration migration in replaced.AsEnumerable().Reverse())
            {
                if (File.Exists(migration.BackupPath))
                    File.Copy(migration.BackupPath, migration.Path, overwrite: true);
            }
            throw;
        }
        finally
        {
            foreach (Migration migration in migrations)
            {
                try { if (File.Exists(migration.TemporaryPath)) File.Delete(migration.TemporaryPath); }
                catch (IOException) { }
            }
        }

        Console.WriteLine($"Transferred {migrations.Count} save(s) to account '{accountId}':");
        foreach (Migration migration in migrations)
            Console.WriteLine($"  slot {migration.Slot}: {migration.CharacterName}");
        Console.WriteLine("Original saves backed up to: " + backupDirectory);
        Console.WriteLine("Only owner_key was changed. Character data, inventory, pets, and island fields were preserved.");
        return 0;
    }

    private static int SelfTest()
    {
        string root = Path.Combine(Path.GetTempPath(), "durango-owner-migration-" + Guid.NewGuid().ToString("N"));
        string saveDirectory = Path.Combine(root, "offline", "nx");
        string databasePath = Path.Combine(root, "auth", "accounts.sqlite3");
        Directory.CreateDirectory(saveDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

        const string targetOwner = "target-owner-key";
        const string oldOwner = "legacy-owner-key";
        const string foreignOwner = "foreign-owner-key";

        try
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = @"
CREATE TABLE accounts (account_id TEXT PRIMARY KEY, owner_key TEXT NOT NULL UNIQUE);
INSERT INTO accounts (account_id, owner_key) VALUES
('migration-test', 'target-owner-key'),
('other-account', 'foreign-owner-key');";
                command.ExecuteNonQuery();
            }

            string slot1 = """{"player_slot":1,"player_info":{"player_name":"62950e70"}}""";
            string slot2 = """{"player_slot":2,"owner_key":"legacy-owner-key","player_info":{"player_name":"Mayra","player_entity_id":"entity-mayra"},"inventory_items":[{"id":"kept-item"}],"personal_region_id":"personal-mayra"}""";
            string slot3 = """{"player_slot":3,"owner_key":"different-owner-key","player_info":{"player_name":"Other"},"inventory_items":[]}""";
            string slot4 = """{"player_slot":4,"owner_key":"foreign-owner-key","player_info":{"player_name":"Protected"},"inventory_items":[]}""";

            File.WriteAllText(Path.Combine(saveDirectory, "1.player"), slot1);
            File.WriteAllText(Path.Combine(saveDirectory, "2.player"), slot2);
            File.WriteAllText(Path.Combine(saveDirectory, "3.player"), slot3);
            File.WriteAllText(Path.Combine(saveDirectory, "4.player"), slot4);

            string[] previewArgs =
            {
                databasePath, saveDirectory, "migration-test", "2", "Mayra", "--server-stopped", "--preview"
            };
            if (Run(previewArgs) != 0)
                throw new InvalidOperationException("Migration preview did not complete.");
            if (File.ReadAllText(Path.Combine(saveDirectory, "2.player")) != slot2)
                throw new InvalidOperationException("Preview changed a player save.");

            string[] applyArgs = previewArgs.ToArray();
            applyArgs[^1] = "--apply";
            if (Run(applyArgs) != 0)
                throw new InvalidOperationException("Migration apply did not complete.");

            JsonObject migrated = ParseObject(File.ReadAllText(Path.Combine(saveDirectory, "2.player")), "self-test slot 2");
            if (ReadOptionalString(GetProperty(migrated, "owner_key")) != targetOwner)
                throw new InvalidOperationException("Confirmed character did not receive the target owner.");
            if (GetProperty(migrated, "personal_region_id")?.ToString() != "personal-mayra" ||
                GetProperty(migrated, "inventory_items")?.ToJsonString() != "[{\"id\":\"kept-item\"}]")
                throw new InvalidOperationException("Character data changed outside owner_key.");

            JsonObject untouchedOrphan = ParseObject(File.ReadAllText(Path.Combine(saveDirectory, "1.player")), "self-test slot 1");
            if (GetProperty(untouchedOrphan, "owner_key") != null)
                throw new InvalidOperationException("Ownerless save was modified.");

            JsonObject untouchedOther = ParseObject(File.ReadAllText(Path.Combine(saveDirectory, "3.player")), "self-test slot 3");
            if (ReadOptionalString(GetProperty(untouchedOther, "owner_key")) != "different-owner-key")
                throw new InvalidOperationException("Save with another owner key was modified.");

            string backupDirectory = Directory.GetDirectories(saveDirectory, "_owner-migration-backup-*").Single();
            if (File.ReadAllText(Path.Combine(backupDirectory, "2.player")) != slot2)
                throw new InvalidOperationException("Original player save backup is missing or different.");

            bool foreignOwnerRefused = false;
            try
            {
                Run(new[]
                {
                    databasePath, saveDirectory, "migration-test", "4", "Protected", "--server-stopped", "--preview"
                });
            }
            catch (InvalidOperationException)
            {
                foreignOwnerRefused = true;
            }

            if (!foreignOwnerRefused)
                throw new InvalidOperationException("A save already owned by another registered account was not refused.");

            JsonObject protectedSave = ParseObject(File.ReadAllText(Path.Combine(saveDirectory, "4.player")), "self-test slot 4");
            if (ReadOptionalString(GetProperty(protectedSave, "owner_key")) != foreignOwner)
                throw new InvalidOperationException("Refused foreign save was modified.");

            Console.WriteLine("PASS migration preview is read-only");
            Console.WriteLine("PASS migration changes only saves sharing the confirmed old owner key");
            Console.WriteLine("PASS ownerless and differently owned saves remain unchanged");
            Console.WriteLine("PASS migration preserves inventory and personal-island data");
            Console.WriteLine("PASS migration creates an exact original backup");
            Console.WriteLine("PASS migration refuses an owner key registered to another account");
            return 0;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void EnsureServerStopped()
    {
        foreach (int port in new[] { 8190, 8191 })
        {
            var listener = new TcpListener(IPAddress.Any, port);
            try
            {
                listener.Start();
            }
            catch (SocketException)
            {
                throw new InvalidOperationException(
                    $"Port {port} is still in use. Stop the Durango server before migrating player ownership.");
            }
            finally
            {
                listener.Stop();
            }
        }
    }

    private static string ReadFileExclusively(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string ReadAccountOwnerKey(string databasePath, string accountId)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT owner_key FROM accounts WHERE account_id = $account_id COLLATE NOCASE LIMIT 1;";
        command.Parameters.AddWithValue("$account_id", accountId);
        return command.ExecuteScalar() as string
            ?? throw new InvalidOperationException($"Account '{accountId}' does not exist in the authentication database.");
    }

    private static string? FindAccountForOwnerKey(string databasePath, string ownerKey)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT account_id FROM accounts WHERE owner_key = $owner_key LIMIT 1;";
        command.Parameters.AddWithValue("$owner_key", ownerKey);
        return command.ExecuteScalar() as string;
    }

    private static JsonObject ParseObject(string json, string source)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject
                ?? throw new InvalidDataException("The JSON root is not an object.");
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            throw new InvalidDataException("Could not parse player save " + source + ": " + error.Message, error);
        }
    }

    private static JsonNode? GetProperty(JsonObject value, string name)
    {
        string? key = FindPropertyName(value, name);
        return key == null ? null : value[key];
    }

    private static string? FindPropertyName(JsonObject value, string name) =>
        value.Select(item => item.Key)
            .FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));

    private static string? ReadOptionalString(JsonNode? value)
    {
        if (value == null) return null;
        try { return value.GetValue<string>(); }
        catch (InvalidOperationException) { return value.ToString(); }
        catch (FormatException) { return value.ToString(); }
    }

    private static int ReadInt(JsonNode? value, string field, string path)
    {
        if (value == null || !int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            throw new InvalidDataException($"Missing or invalid {field} in {path}.");
        return parsed;
    }

    private static string ReadCharacterName(JsonObject player, string path)
    {
        JsonNode? infoNode = GetProperty(player, "player_info");
        if (infoNode is not JsonObject info)
            throw new InvalidDataException("Missing player_info in " + path);

        string? name = ReadOptionalString(GetProperty(info, "player_name"))
            ?? ReadOptionalString(GetProperty(info, "name"));
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("Missing player name in " + path);
        return name;
    }
}
