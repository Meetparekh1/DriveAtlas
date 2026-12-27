using Microsoft.Data.Sqlite;

namespace SmartDiskHub.Infrastructure;

public interface IDatabaseMigration
{
    int Version { get; }
    string Description { get; }
    void Apply(SqliteConnection connection, SqliteTransaction transaction);
}

public sealed class DatabaseVersionTooNewException(string dbName, int dbVersion, int supportedVersion)
    : InvalidOperationException(
        $"The database '{dbName}' uses schema version {dbVersion}, which is newer than this version of SmartDiskHub supports ({supportedVersion}). " +
        "Please update SmartDiskHub before opening it.")
{
    public string DbName { get; } = dbName;
    public int DbVersion { get; } = dbVersion;
    public int SupportedVersion { get; } = supportedVersion;
}

/// <summary>
/// Manages numbered, transactional SQLite schema migrations with mandatory pre-migration backups.
/// </summary>
public static class DatabaseMigrationRunner
{
    public static int GetCurrentVersion(SqliteConnection connection)
    {
        var tableVersion = 0;
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(1) FROM sqlite_schema WHERE type='table' AND name='schema_version';";
        var hasTable = Convert.ToInt32(check.ExecuteScalar()) > 0;
        if (hasTable)
        {
            using var maxCmd = connection.CreateCommand();
            maxCmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version;";
            tableVersion = Convert.ToInt32(maxCmd.ExecuteScalar());
        }

        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA user_version;";
        var pragmaVersion = Convert.ToInt32(pragma.ExecuteScalar());
        return Math.Max(tableVersion, pragmaVersion);
    }

    public static string? BackupBeforeMigration(string dbPath, int currentVersion, Action<string>? log = null)
    {
        if (!File.Exists(dbPath)) return null;
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath))!;
        var backupsDir = Path.Combine(dir, "backups");
        Directory.CreateDirectory(backupsDir);

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff");
        var backupPath = Path.Combine(backupsDir, $"pre-migration-{currentVersion}-{stamp}.db");

        File.Copy(dbPath, backupPath, overwrite: false);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = dbPath + suffix;
            if (File.Exists(sidecar))
                File.Copy(sidecar, backupPath + suffix, overwrite: false);
        }

        log?.Invoke($"Created pre-migration backup '{backupPath}'.");
        return backupPath;
    }

    public static int Migrate(
        SqliteConnection connection,
        string dbPath,
        IReadOnlyList<IDatabaseMigration> migrations,
        int supportedVersion,
        Action<string>? log = null)
    {
        var currentVersion = GetCurrentVersion(connection);
        var dbName = Path.GetFileName(dbPath);
        if (currentVersion > supportedVersion)
            throw new DatabaseVersionTooNewException(dbName, currentVersion, supportedVersion);

        var pending = migrations
            .Where(m => m.Version > currentVersion && m.Version <= supportedVersion)
            .OrderBy(m => m.Version)
            .ToList();

        if (pending.Count == 0)
        {
            EnsureSchemaVersionTable(connection, transaction: null);
            return currentVersion;
        }

        if (File.Exists(dbPath) && new FileInfo(dbPath).Length > 0)
            BackupBeforeMigration(dbPath, currentVersion, log);

        foreach (var migration in pending)
        {
            using var tx = connection.BeginTransaction();
            EnsureSchemaVersionTable(connection, tx);
            migration.Apply(connection, tx);

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT OR REPLACE INTO schema_version (version, description, applied_at)
                    VALUES ($version, $description, $applied_at);
                    """;
                insert.Parameters.AddWithValue("$version", migration.Version);
                insert.Parameters.AddWithValue("$description", migration.Description);
                insert.Parameters.AddWithValue("$applied_at", DateTimeOffset.UtcNow.ToString("O"));
                insert.ExecuteNonQuery();
            }

            using (var setUserVersion = connection.CreateCommand())
            {
                setUserVersion.Transaction = tx;
                setUserVersion.CommandText = $"PRAGMA user_version={migration.Version};";
                setUserVersion.ExecuteNonQuery();
            }

            tx.Commit();
            currentVersion = migration.Version;
            log?.Invoke($"Applied migration v{migration.Version} ({migration.Description}) to '{dbName}'.");
        }

        return currentVersion;
    }

    public static void EnsureSchemaVersionTable(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_version (
                version INTEGER PRIMARY KEY,
                description TEXT NOT NULL,
                applied_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }
}
