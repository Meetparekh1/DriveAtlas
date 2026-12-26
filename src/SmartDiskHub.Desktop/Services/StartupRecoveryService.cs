using System.IO;
using Microsoft.Data.Sqlite;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.Services;

public sealed record StartupRecoveryReport(
    bool HadUncleanShutdown,
    bool CatalogueRebuilt,
    bool HubStateCorrupt,
    string? HubStateBackupPath,
    int ReconciledDeletes);

/// <summary>
/// Runs fast startup integrity checks (PRAGMA quick_check), detects unclean shutdowns via running.lock,
/// runs background PRAGMA integrity_check when needed, and protects hub-state.db from silent data loss.
/// </summary>
public static class StartupRecoveryService
{
    private const string LockFileName = "running.lock";

    public static bool HasUncleanShutdownMarker(string stateDir) =>
        File.Exists(Path.Combine(stateDir, LockFileName));

    public static void MarkSessionStarted(string stateDir)
    {
        try
        {
            Directory.CreateDirectory(stateDir);
            File.WriteAllText(Path.Combine(stateDir, LockFileName), DateTimeOffset.UtcNow.ToString("O"));
        }
        catch { }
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

    public static bool QuickCheckSqlite(string dbPath)
    {
        if (!File.Exists(dbPath)) return true;
        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;Mode=ReadOnly");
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
            using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;Mode=ReadOnly");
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

    public static async Task<StartupRecoveryReport> RunStartupChecksAsync(
        string catalogueDbPath,
        string hubStateDbPath,
        string stateDir,
        LocalStateStore stateStore,
        OperationProgressService? progress,
        AppLogService? log)
    {
        bool unclean = HasUncleanShutdownMarker(stateDir);
        MarkSessionStarted(stateDir);

        bool hubStateCorrupt = false;
        string? hubBackupPath = null;

        // 1. hub-state.db: NEVER silently rebuild; keep a backup copy if corrupt
        if (!QuickCheckSqlite(hubStateDbPath))
        {
            hubStateCorrupt = true;
            hubBackupPath = $"{hubStateDbPath}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
            try
            {
                if (File.Exists(hubStateDbPath)) File.Copy(hubStateDbPath, hubBackupPath, overwrite: true);
                DeleteSqliteWithSidecars(hubStateDbPath);
                log?.Warn("StartupRecovery", $"hub-state.db failed quick_check. Backed up to {AppLogService.RedactPath(hubBackupPath)}");
            }
            catch (Exception ex)
            {
                log?.Error("StartupRecovery", ex);
            }
        }

        int reconciled = 0;
        try
        {
            reconciled = await stateStore.ReconcilePendingDeletesAsync();
        }
        catch (Exception ex)
        {
            log?.Error("DeleteReconcile", ex);
        }

        // 2. catalogue.db: quick_check; full integrity_check if unclean shutdown or quick_check failed
        bool catalogueQuickOk = QuickCheckSqlite(catalogueDbPath);
        bool catalogueRebuilt = false;

        if (!catalogueQuickOk || unclean)
        {
            using var cts = new CancellationTokenSource();
            progress?.Report(new OperationProgress(
                "integrity", AppPage.Settings,
                unclean ? "Checking catalogue after unclean shutdown…" : "Checking catalogue integrity…",
                CancelAction: () => cts.Cancel()), force: true);
            try
            {
                bool fullOk = await Task.Run(() => FullIntegrityCheckSqlite(catalogueDbPath, cts.Token), cts.Token);
                if (!fullOk)
                {
                    DeleteSqliteWithSidecars(catalogueDbPath);
                    catalogueRebuilt = true;
                    log?.Warn("StartupRecovery", "catalogue.db failed integrity_check and was reset for rebuild.");
                }
            }
            catch (OperationCanceledException)
            {
                log?.Info("StartupRecovery", "Startup integrity check cancelled by user.");
            }
            finally
            {
                progress?.Complete("integrity");
            }
        }

        return new StartupRecoveryReport(unclean, catalogueRebuilt, hubStateCorrupt, hubBackupPath, reconciled);
    }

    private static void DeleteSqliteWithSidecars(string dbPath)
    {
        foreach (var p in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
        {
            if (File.Exists(p)) File.Delete(p);
        }
    }
}
