using System.IO;
using Microsoft.Data.Sqlite;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.Services;

public sealed record StartupRecoveryReport(
    bool HadUncleanShutdown,
    bool CatalogueRebuilt,
    bool HubStateCorrupt,
    string? HubStateBackupPath,
    int ReconciledDeletes,
    int CleanedTempFiles = 0,
    string? CatalogueBackupPath = null,
    bool CatalogueRecoveredViaVacuum = false,
    bool CatalogueRecoveredTableByTable = false,
    IReadOnlyList<string>? DrivesNeedingReindex = null,
    string? WarningMessage = null);

/// <summary>
/// Runs fast startup integrity checks (PRAGMA quick_check), detects unclean shutdowns via running.lock,
/// performs non-destructive recovery of catalogue.db (backup -> VACUUM INTO -> table-by-table copy),
/// and protects hub-state.db from silent data loss.
/// </summary>
public static class StartupRecoveryService
{
    private const string LockFileName = "running.lock";

    public static bool HasUncleanShutdownMarker(string stateDir) =>
        File.Exists(Path.Combine(stateDir, LockFileName));

    public static bool MarkSessionStarted(string stateDir)
    {
        try
        {
            Directory.CreateDirectory(stateDir);
            File.WriteAllText(Path.Combine(stateDir, LockFileName), DateTimeOffset.UtcNow.ToString("O"));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void MarkSessionCleanExit(string stateDir)
    {
        try
        {
            var path = Path.Combine(stateDir, LockFileName);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static SqliteConnection OpenSqliteReadOnly(string dbPath)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
        return new SqliteConnection(cs);
    }

    public static bool QuickCheckSqlite(string dbPath)
    {
        if (!File.Exists(dbPath)) return true;
        try
        {
            using var conn = OpenSqliteReadOnly(dbPath);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check;";
            var result = cmd.ExecuteScalar() as string;
            return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool FullIntegrityCheckSqlite(string dbPath, CancellationToken token = default)
    {
        if (!File.Exists(dbPath)) return true;
        try
        {
            using var conn = OpenSqliteReadOnly(dbPath);
            conn.Open();
            if (token.CanBeCanceled)
                SQLitePCL.raw.sqlite3_progress_handler(conn.Handle, 4096, static s => ((CancellationToken)s).IsCancellationRequested ? 1 : 0, token);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check;";
            var result = cmd.ExecuteScalar() as string;
            return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Pre-open integrity check for catalogue.db and hub-state.db (runs before opening repository or LocalStateStore connections).
    /// Never deletes catalogue.db; backs up corrupt files to <c>backups/catalogue-corrupt-&lt;utc&gt;.db</c>,
    /// tries VACUUM INTO, falls back to read-only table-by-table copy skipping bad rows, and swaps in the recovered file.
    /// </summary>
    public static async Task<StartupRecoveryReport> RunPreOpenChecksAsync(
        string catalogueDbPath,
        string hubStateDbPath,
        string stateDir,
        AppLogService? log,
        bool hadUncleanShutdown,
        Action<string, string>? onToastError = null,
        CancellationToken token = default)
    {
        bool hubStateCorrupt = false;
        string? hubBackupPath = null;
        string? catalogueBackupPath = null;
        bool catalogueRecovered = false;
        bool recoveredViaVacuum = false;
        bool recoveredTableByTable = false;
        var drivesNeedingReindex = new List<string>();
        string? warningMessage = null;

        // 1. hub-state.db: back up if corrupt (never silently discard)
        if (!await Task.Run(() => QuickCheckSqlite(hubStateDbPath), token))
        {
            hubStateCorrupt = true;
            var backupsDir = Path.Combine(stateDir, "backups");
            try
            {
                Directory.CreateDirectory(backupsDir);
                hubBackupPath = Path.Combine(backupsDir, $"hub-state-corrupt-{DateTime.UtcNow:yyyyMMddTHHmmssZ}.db");
                CopySqliteWithSidecars(hubStateDbPath, hubBackupPath);
                DeleteSqliteSidecars(hubStateDbPath);
                if (File.Exists(hubStateDbPath)) File.Delete(hubStateDbPath);
                log?.Warn("StartupRecovery", $"hub-state.db failed quick_check. Backed up to {AppLogService.RedactPath(hubBackupPath)}");
            }
            catch (Exception ex) when (ex is IOException or SqliteException)
            {
                log?.Error("StartupRecovery", ex);
                warningMessage = $"State DB recovery error: {ex.Message}";
                onToastError?.Invoke("State database recovery error", ex.Message);
            }
        }

        // 2. catalogue.db: quick_check; full integrity_check if unclean shutdown or quick_check failed
        bool catalogueQuickOk = await Task.Run(() => QuickCheckSqlite(catalogueDbPath), token);
        if (!catalogueQuickOk || hadUncleanShutdown)
        {
            try
            {
                bool fullOk = catalogueQuickOk && await Task.Run(() => FullIntegrityCheckSqlite(catalogueDbPath, token), token);
                if (!fullOk)
                {
                    var recovery = await Task.Run(() => RecoverCatalogueNonDestructively(catalogueDbPath, stateDir, log, onToastError), token);
                    catalogueBackupPath = recovery.BackupPath;
                    catalogueRecovered = recovery.Recovered;
                    recoveredViaVacuum = recovery.ViaVacuum;
                    recoveredTableByTable = recovery.ViaTableCopy;
                    drivesNeedingReindex.AddRange(recovery.DrivesNeedingReindex);
                    warningMessage ??= recovery.Warning;
                }
            }
            catch (OperationCanceledException)
            {
                log?.Info("StartupRecovery", "Startup integrity check cancelled by user.");
            }
            catch (Exception ex) when (ex is IOException or SqliteException)
            {
                log?.Error("StartupRecovery", ex);
                warningMessage ??= $"Catalogue check error: {ex.Message}";
                onToastError?.Invoke("Catalogue check failed", ex.Message);
            }
        }

        return new StartupRecoveryReport(
            HadUncleanShutdown: hadUncleanShutdown,
            CatalogueRebuilt: catalogueRecovered,
            HubStateCorrupt: hubStateCorrupt,
            HubStateBackupPath: hubBackupPath,
            ReconciledDeletes: 0,
            CleanedTempFiles: 0,
            CatalogueBackupPath: catalogueBackupPath,
            CatalogueRecoveredViaVacuum: recoveredViaVacuum,
            CatalogueRecoveredTableByTable: recoveredTableByTable,
            DrivesNeedingReindex: drivesNeedingReindex,
            WarningMessage: warningMessage);
    }

    public static async Task<StartupRecoveryReport> RunStartupChecksAsync(
        string catalogueDbPath,
        string hubStateDbPath,
        string stateDir,
        LocalStateStore stateStore,
        OperationProgressService? progress,
        AppLogService? log,
        bool runDbIntegrity = true,
        bool? priorUncleanShutdown = null,
        Action<string, string>? onToastError = null)
    {
        bool unclean = priorUncleanShutdown ?? HasUncleanShutdownMarker(stateDir);
        if (!priorUncleanShutdown.HasValue)
            MarkSessionStarted(stateDir);

        StartupRecoveryReport preReport = new(unclean, false, false, null, 0);
        if (runDbIntegrity)
        {
            using var cts = new CancellationTokenSource();
            progress?.Report(new OperationProgress(
                "integrity", AppPage.Settings,
                unclean ? "Checking catalogue after unclean shutdown…" : "Checking catalogue integrity…",
                CancelAction: () => cts.Cancel()), force: true);
            try
            {
                preReport = await RunPreOpenChecksAsync(catalogueDbPath, hubStateDbPath, stateDir, log, unclean, onToastError, cts.Token);
            }
            finally
            {
                progress?.Complete("integrity");
            }
        }

        int reconciled = 0;
        try
        {
            reconciled = await stateStore.ReconcilePendingDeletesAsync();
        }
        catch (Exception ex) when (ex is IOException or SqliteException)
        {
            log?.Error("DeleteReconcile", ex);
            onToastError?.Invoke("Delete reconciliation failed", ex.Message);
        }
        catch (Exception ex)
        {
            log?.Error("DeleteReconcile", ex);
        }

        try
        {
            var pruned = await stateStore.PruneDeletedLogAsync();
            if (pruned > 0)
                log?.Info("DeleteRetention", $"Pruned {pruned:N0} expired deletion log row(s).");
        }
        catch (Exception ex)
        {
            log?.Error("DeleteRetention", ex);
        }

        int cleanedTempFiles = 0;
        try
        {
            cleanedTempFiles = await stateStore.CleanupJournaledTempFilesAsync(msg => log?.Info("TempCleanup", msg));
            if (cleanedTempFiles > 0)
                log?.Info("TempCleanup", $"Deleted {cleanedTempFiles:N0} orphaned temp file(s).");
        }
        catch (Exception ex)
        {
            log?.Error("TempCleanup", ex);
        }

        return preReport with
        {
            ReconciledDeletes = reconciled,
            CleanedTempFiles = cleanedTempFiles
        };
    }

    /// <summary>
    /// Non-destructive catalogue recovery:
    /// 1. Copy catalogue.db (and -wal/-shm) to backups/catalogue-corrupt-&lt;utc&gt;.db.
    /// 2. Try VACUUM INTO a new file.
    /// 3. If that fails, open bad file read-only and copy table-by-table, skipping bad rows.
    /// 4. Swap in recovered file and report drives that need re-indexing.
    /// Never deletes catalogue.db without a verified backup copy.
    /// </summary>
    public static (bool Recovered, string? BackupPath, bool ViaVacuum, bool ViaTableCopy, List<string> DrivesNeedingReindex, string? Warning)
        RecoverCatalogueNonDestructively(
            string catalogueDbPath,
            string stateDir,
            AppLogService? log,
            Action<string, string>? onToastError = null)
    {
        var drivesNeedingReindex = new List<string>();
        if (!File.Exists(catalogueDbPath))
            return (false, null, false, false, drivesNeedingReindex, null);

        var backupsDir = Path.Combine(stateDir, "backups");
        var stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ");
        var backupPath = Path.Combine(backupsDir, $"catalogue-corrupt-{stamp}.db");
        var recoveredTempPath = Path.Combine(stateDir, $"catalogue-recovered-{Guid.NewGuid():N}.db");

        // Step 1: Copy catalogue.db (and -wal/-shm) to backups/
        try
        {
            Directory.CreateDirectory(backupsDir);
            CopySqliteWithSidecars(catalogueDbPath, backupPath);
            log?.Warn("StartupRecovery", $"catalogue.db backed up before recovery to {AppLogService.RedactPath(backupPath)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Error("StartupRecovery", ex);
            var msg = $"Could not back up catalogue.db before recovery: {ex.Message}";
            onToastError?.Invoke("Catalogue backup failed", msg);
            return (false, null, false, false, drivesNeedingReindex, msg);
        }

        // Read known drives before swapping (best effort)
        TryReadDriveNames(catalogueDbPath, drivesNeedingReindex);

        // Step 2: Try VACUUM INTO a new file
        bool viaVacuum = false;
        bool viaTableCopy = false;
        try
        {
            if (File.Exists(recoveredTempPath)) File.Delete(recoveredTempPath);
            using (var src = OpenSqliteReadOnly(catalogueDbPath))
            {
                src.Open();
                using var cmd = src.CreateCommand();
                var escaped = recoveredTempPath.Replace("'", "''");
                cmd.CommandText = $"VACUUM INTO '{escaped}';";
                cmd.ExecuteNonQuery();
            }

            if (QuickCheckSqlite(recoveredTempPath))
            {
                viaVacuum = true;
                log?.Info("StartupRecovery", "catalogue.db recovered via VACUUM INTO.");
            }
            else
            {
                TryDeleteFile(recoveredTempPath);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            log?.Warn("StartupRecovery", $"VACUUM INTO failed ({ex.Message}); attempting table-by-table recovery.");
            TryDeleteFile(recoveredTempPath);
        }

        // Step 3: Fallback — open bad file read-only and copy table-by-table, skipping bad rows
        if (!viaVacuum)
        {
            try
            {
                int copiedRows = CopyTableByTableReadOnly(catalogueDbPath, recoveredTempPath, log, out int skippedRows);
                if (File.Exists(recoveredTempPath) && QuickCheckSqlite(recoveredTempPath))
                {
                    viaTableCopy = true;
                    log?.Warn("StartupRecovery", $"catalogue.db recovered table-by-table ({copiedRows} rows copied, {skippedRows} skipped).");
                }
                else
                {
                    TryDeleteFile(recoveredTempPath);
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException)
            {
                log?.Error("StartupRecovery", ex);
                TryDeleteFile(recoveredTempPath);
                var msg = $"Could not recover catalogue.db automatically. Backup saved at {Path.GetFileName(backupPath)}.";
                onToastError?.Invoke("Catalogue recovery failed", ex.Message);
                return (false, backupPath, false, false, drivesNeedingReindex, msg);
            }
        }

        // Step 4: Swap in recovered file
        if (viaVacuum || viaTableCopy)
        {
            try
            {
                DeleteSqliteSidecars(catalogueDbPath);
                File.Move(recoveredTempPath, catalogueDbPath, overwrite: true);
                DeleteSqliteSidecars(recoveredTempPath);

                // Ensure we also note drives present in the recovered file if list was empty
                if (drivesNeedingReindex.Count == 0)
                    TryReadDriveNames(catalogueDbPath, drivesNeedingReindex);

                return (true, backupPath, viaVacuum, viaTableCopy, drivesNeedingReindex, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Error("StartupRecovery", ex);
                TryDeleteFile(recoveredTempPath);
                var msg = $"Could not swap recovered catalogue into place: {ex.Message}";
                onToastError?.Invoke("Catalogue swap failed", msg);
                return (false, backupPath, viaVacuum, viaTableCopy, drivesNeedingReindex, msg);
            }
        }

        var warn = $"Catalogue recovery could not produce a valid database. Original preserved; backup saved at {Path.GetFileName(backupPath)}.";
        onToastError?.Invoke("Catalogue recovery incomplete", warn);
        return (false, backupPath, false, false, drivesNeedingReindex, warn);
    }

    private static int CopyTableByTableReadOnly(string sourceDbPath, string targetDbPath, AppLogService? log, out int skippedRows)
    {
        skippedRows = 0;
        int copiedRows = 0;
        TryDeleteFile(targetDbPath);

        using var src = OpenSqliteReadOnly(sourceDbPath);
        src.Open();
        var dstCs = new SqliteConnectionStringBuilder { DataSource = targetDbPath, Pooling = false }.ToString();
        using var dst = new SqliteConnection(dstCs);
        dst.Open();

        var tables = new List<(string Name, string Sql)>();
        var indexes = new List<string>();
        using (var schemaCmd = src.CreateCommand())
        {
            schemaCmd.CommandText = "SELECT type, name, sql FROM sqlite_master WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite_%' ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 ELSE 2 END;";
            using var reader = schemaCmd.ExecuteReader();
            while (reader.Read())
            {
                var type = reader.GetString(0);
                var name = reader.GetString(1);
                var sql = reader.GetString(2);
                if (string.Equals(type, "table", StringComparison.OrdinalIgnoreCase))
                    tables.Add((name, sql));
                else
                    indexes.Add(sql);
            }
        }

        // Create tables (skip virtual tables like FTS5 shadow tables during direct copy if they fail)
        var createdTables = new List<string>();
        foreach (var (name, sql) in tables)
        {
            try
            {
                using var create = dst.CreateCommand();
                create.CommandText = sql;
                create.ExecuteNonQuery();
                createdTables.Add(name);
            }
            catch (SqliteException ex)
            {
                log?.Warn("StartupRecovery", $"Skipped creating schema object '{name}': {ex.Message}");
            }
        }

        // Copy rows table by table, skipping bad rows
        foreach (var table in createdTables)
        {
            try
            {
                using var tx = dst.BeginTransaction();
                using var select = src.CreateCommand();
                select.CommandText = $"SELECT * FROM \"{table.Replace("\"", "\"\"")}\";";
                using var reader = select.ExecuteReader();
                var fieldCount = reader.FieldCount;
                if (fieldCount == 0)
                {
                    tx.Commit();
                    continue;
                }

                var paramNames = Enumerable.Range(0, fieldCount).Select(i => $"$p{i}").ToArray();
                using var insert = dst.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = $"INSERT OR IGNORE INTO \"{table.Replace("\"", "\"\"")}\" VALUES ({string.Join(",", paramNames)});";
                var parameters = paramNames.Select(p =>
                {
                    var param = insert.CreateParameter();
                    param.ParameterName = p;
                    insert.Parameters.Add(param);
                    return param;
                }).ToArray();

                while (true)
                {
                    bool hasRow;
                    try { hasRow = reader.Read(); }
                    catch (SqliteException)
                    {
                        skippedRows++;
                        break;
                    }
                    if (!hasRow) break;

                    try
                    {
                        for (int i = 0; i < fieldCount; i++)
                            parameters[i].Value = reader.IsDBNull(i) ? DBNull.Value : reader.GetValue(i);
                        insert.ExecuteNonQuery();
                        copiedRows++;
                    }
                    catch (SqliteException)
                    {
                        skippedRows++;
                    }
                }
                tx.Commit();
            }
            catch (SqliteException ex)
            {
                skippedRows++;
                log?.Warn("StartupRecovery", $"Partial/skipped copy for table '{table}': {ex.Message}");
            }
        }

        // Recreate indexes / triggers best-effort
        foreach (var sql in indexes)
        {
            try
            {
                using var idxCmd = dst.CreateCommand();
                idxCmd.CommandText = sql;
                idxCmd.ExecuteNonQuery();
            }
            catch (SqliteException)
            {
                // Ignore index/trigger recreate failures; catalogue migrations/rebuild handle missing indexes
            }
        }

        return copiedRows;
    }

    private static void TryReadDriveNames(string dbPath, List<string> target)
    {
        try
        {
            using var conn = OpenSqliteReadOnly(dbPath);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM disks;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!r.IsDBNull(0))
                {
                    var name = r.GetString(0);
                    if (!string.IsNullOrWhiteSpace(name) && !target.Contains(name, StringComparer.OrdinalIgnoreCase))
                        target.Add(name);
                }
            }
        }
        catch
        {
            // Best-effort only
        }
    }

    private static void CopySqliteWithSidecars(string srcDbPath, string dstDbPath)
    {
        if (File.Exists(srcDbPath))
            File.Copy(srcDbPath, dstDbPath, overwrite: true);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var srcSidecar = srcDbPath + suffix;
            if (File.Exists(srcSidecar))
                File.Copy(srcSidecar, dstDbPath + suffix, overwrite: true);
        }
    }

    private static void DeleteSqliteSidecars(string dbPath)
    {
        foreach (var p in new[] { dbPath + "-wal", dbPath + "-shm" })
            TryDeleteFile(p);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
