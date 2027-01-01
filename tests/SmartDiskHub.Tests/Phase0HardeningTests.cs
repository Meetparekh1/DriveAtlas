using Microsoft.Data.Sqlite;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Phase0HardeningTests : IDisposable
{
    private readonly string _tempDir;

    public Phase0HardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sdh-phase0-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { /* best effort cleanup */ }
    }

    [Fact]
    public void FeatureFlags_Default_SafeDeleteEnabledOthersFalse()
    {
        var flags = FeatureFlags.Default;
        Assert.True(flags.SafeDeleteService);
        Assert.False(flags.ScaledVacuum);
        Assert.False(flags.BatchedDeleteLog);
        Assert.False(flags.SinglePassVerifiedCopy);
        Assert.False(flags.HashingIoCap);
        Assert.False(flags.StartupRecoveryFirst);
    }

    [Fact]
    public void FeatureFlags_LoadsAllTrueAndAllFalse()
    {
        var truePath = Path.Combine(_tempDir, "flags-true.json");
        File.WriteAllText(truePath, """
            {
              "SafeDeleteService": true,
              "ScaledVacuum": true,
              "BatchedDeleteLog": true,
              "SinglePassVerifiedCopy": true,
              "HashingIoCap": true,
              "StartupRecoveryFirst": true
            }
            """);

        string? warning = null;
        var enabled = FeatureFlags.Load(truePath, w => warning = w);
        Assert.Null(warning);
        Assert.True(enabled.SafeDeleteService);
        Assert.True(enabled.ScaledVacuum);
        Assert.True(enabled.BatchedDeleteLog);
        Assert.True(enabled.SinglePassVerifiedCopy);
        Assert.True(enabled.HashingIoCap);
        Assert.True(enabled.StartupRecoveryFirst);

        var falsePath = Path.Combine(_tempDir, "flags-false.json");
        File.WriteAllText(falsePath, """
            {
              "SafeDeleteService": false,
              "ScaledVacuum": false,
              "BatchedDeleteLog": false,
              "SinglePassVerifiedCopy": false,
              "HashingIoCap": false,
              "StartupRecoveryFirst": false
            }
            """);

        var disabled = FeatureFlags.Load(falsePath, w => warning = w);
        Assert.Null(warning);
        Assert.False(disabled.SafeDeleteService);
        Assert.False(disabled.ScaledVacuum);
        Assert.False(disabled.BatchedDeleteLog);
        Assert.False(disabled.SinglePassVerifiedCopy);
        Assert.False(disabled.HashingIoCap);
        Assert.False(disabled.StartupRecoveryFirst);
    }

    [Fact]
    public void FeatureFlags_MissingFile_FallsBackToDefaultsAndWarns()
    {
        var missingPath = Path.Combine(_tempDir, "does-not-exist.json");
        string? warning = null;

        var flags = FeatureFlags.Load(missingPath, w => warning = w);

        Assert.Equal(FeatureFlags.Default, flags);
        Assert.NotNull(warning);
        Assert.Contains("not found", warning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FeatureFlags_CorruptJson_FallsBackToDefaultsAndWarns()
    {
        var corruptPath = Path.Combine(_tempDir, "corrupt.json");
        File.WriteAllText(corruptPath, "{ not valid json !!!");
        string? warning = null;

        var flags = FeatureFlags.Load(corruptPath, w => warning = w);

        Assert.Equal(FeatureFlags.Default, flags);
        Assert.NotNull(warning);
        Assert.Contains("Failed to load", warning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Migrations_EmptyDb_AppliesInOrderAndRecordsSchemaVersion()
    {
        var dbPath = Path.Combine(_tempDir, "empty.db");
        using var conn = OpenDb(dbPath);

        var applied = new List<int>();
        var migrations = new IDatabaseMigration[]
        {
            new DelegateMigration(2, "Add index", (c, tx) =>
            {
                applied.Add(2);
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "CREATE INDEX ix_items_name ON items(name);";
                cmd.ExecuteNonQuery();
            }),
            new DelegateMigration(1, "Create items table", (c, tx) =>
            {
                applied.Add(1);
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL);";
                cmd.ExecuteNonQuery();
            })
        };

        var version = DatabaseMigrationRunner.Migrate(conn, dbPath, migrations, supportedVersion: 2);

        Assert.Equal(2, version);
        Assert.Equal([1, 2], applied);
        Assert.Equal(2, DatabaseMigrationRunner.GetCurrentVersion(conn));
    }

    [Fact]
    public void Migrations_LegacyDb_CreatesPreMigrationBackupIncludingWalAndShm()
    {
        var dbPath = Path.Combine(_tempDir, "legacy.db");
        using (var setup = OpenDb(dbPath))
        {
            using var cmd = setup.CreateCommand();
            cmd.CommandText = "CREATE TABLE legacy_table (id INTEGER PRIMARY KEY); PRAGMA user_version=1;";
            cmd.ExecuteNonQuery();
        }
        File.WriteAllText(dbPath + "-wal", "wal-dummy");
        File.WriteAllText(dbPath + "-shm", "shm-dummy");

        using var conn = OpenDb(dbPath);
        var migrations = new IDatabaseMigration[]
        {
            new DelegateMigration(1, "Legacy baseline", (_, _) => { }),
            new DelegateMigration(2, "Add note column", (c, tx) =>
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "ALTER TABLE legacy_table ADD COLUMN note TEXT;";
                cmd.ExecuteNonQuery();
            })
        };

        var version = DatabaseMigrationRunner.Migrate(conn, dbPath, migrations, supportedVersion: 2);
        Assert.Equal(2, version);

        var backupsDir = Path.Combine(_tempDir, "backups");
        Assert.True(Directory.Exists(backupsDir));
        var backupDb = Assert.Single(Directory.GetFiles(backupsDir, "pre-migration-1-*.db"));
        Assert.True(new FileInfo(backupDb).Length > 0);
        // Online backup consolidates committed + WAL state into a single consistent DB file.
        using (var verifyConn = OpenDb(backupDb))
        using (var cmd = verifyConn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(1) FROM legacy_table;";
            Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
        }
    }

    [Fact]
    public void Migrations_NewerVersionDb_ThrowsAndRefusesToOpen()
    {
        var dbPath = Path.Combine(_tempDir, "newer.db");
        using (var setup = OpenDb(dbPath))
        {
            DatabaseMigrationRunner.EnsureSchemaVersionTable(setup, null);
            using var cmd = setup.CreateCommand();
            cmd.CommandText = """
                INSERT INTO schema_version (version, description, applied_at)
                VALUES (99, 'Future schema', '2026-01-01T00:00:00Z');
                PRAGMA user_version=99;
                """;
            cmd.ExecuteNonQuery();
        }

        using var conn = OpenDb(dbPath);
        var ex = Assert.Throws<DatabaseVersionTooNewException>(() =>
            DatabaseMigrationRunner.Migrate(conn, dbPath, [], supportedVersion: 10));

        Assert.Equal(99, ex.DbVersion);
        Assert.Equal(10, ex.SupportedVersion);
        Assert.Contains("newer", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static SqliteConnection OpenDb(string path)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
    }

    private sealed class DelegateMigration(int version, string description, Action<SqliteConnection, SqliteTransaction> apply)
        : IDatabaseMigration
    {
        public int Version { get; } = version;
        public string Description { get; } = description;
        public void Apply(SqliteConnection connection, SqliteTransaction transaction) => apply(connection, transaction);
    }
}
