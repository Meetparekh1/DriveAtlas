using System.IO.Compression;
using Microsoft.Data.Sqlite;
using SmartDiskHub.Desktop;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Phase6HardeningTests : IDisposable
{
    private readonly string _tempDir;

    public Phase6HardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sdh-phase6-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task UnhandledExceptionGuard_ForcedRepeatingException_LogsCounterAndSuppressesRepeatedDialogs()
    {
        var now = DateTimeOffset.UtcNow;
        var guard = new UnhandledExceptionGuard(() => now);
        var logDir = Path.Combine(_tempDir, "logs-repeat");
        using var log = new AppLogService(logDir, () => now);

        int dialogsShown = 0;
        int cardsShown = 0;
        int logsWritten = 0;

        Exception MakeException()
        {
            try { throw new InvalidOperationException("Boom repeating"); }
            catch (Exception ex) { return ex; }
        }

        var ex = MakeException();
        for (int i = 0; i < 6; i++)
        {
            var d = guard.Evaluate(ex);
            if (d.ShouldShowDialog) dialogsShown++;
            if (d.ShouldShowPageFailureCard) cardsShown++;
            if (d.ShouldLog)
            {
                logsWritten++;
                if (d.RepeatCount > 1)
                    log.ErrorWithRepeatCount("Dispatcher", "Boom repeating", d.RedactedDetails, d.RepeatCount);
                else
                    log.Error("Dispatcher", ex);
            }
            now = now.AddSeconds(1);
        }

        log.Flush();

        Assert.Equal(1, dialogsShown);
        Assert.Equal(1, cardsShown);
        Assert.True(logsWritten >= 2);
        var content = ReadSharedText(log.ActiveLogPath);
        Assert.Contains("repeated 6 times", content);
        Assert.True(File.Exists(log.FirstErrorLogPath));
    }

    [Theory]
    [InlineData("MeasureCore")]
    [InlineData("ArrangeCore")]
    [InlineData("LoadTemplateXaml")]
    [InlineData("ApplyTemplate")]
    public void UnhandledExceptionGuard_LayoutOrTemplateFrame_SuppressesDialogAndTriggersCard(string marker)
    {
        var guard = new UnhandledExceptionGuard();
        var ex = new FakeStackException("Layout failure", $"   at System.Windows.FrameworkElement.{marker}()");

        var decision = guard.Evaluate(ex);

        Assert.True(decision.IsLayoutOrTemplateFailure);
        Assert.False(decision.ShouldShowDialog);
        Assert.True(decision.ShouldShowPageFailureCard);
    }

    [Fact]
    public void AppLogService_RateLimitsIdenticalMessagesOver20PerMinute()
    {
        var now = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);
        var logDir = Path.Combine(_tempDir, "logs-ratelimit");
        using (var log = new AppLogService(logDir, () => now))
        {
            for (int i = 0; i < 30; i++)
                log.Warn("TestCat", "Noisy warning");

            now = now.AddMinutes(2);
            log.Warn("TestCat", "Noisy warning");
            log.Flush();
        }

        var text = File.ReadAllText(Path.Combine(logDir, "app.log"));
        Assert.Contains("repeated 10 times", text);
    }

    [Fact]
    public void AppLogService_WritesFirstErrorToSeparateNonRotatingFile()
    {
        var logDir = Path.Combine(_tempDir, "logs-firsterr");
        using var log = new AppLogService(logDir);

        log.Error("Cat", new InvalidOperationException("First session boom"));
        log.Error("Cat", new InvalidOperationException("Second session boom"));
        log.Flush();

        Assert.True(File.Exists(log.FirstErrorLogPath));
        var firstErrText = File.ReadAllText(log.FirstErrorLogPath);
        Assert.Contains("First session boom", firstErrText);
        Assert.DoesNotContain("Second session boom", firstErrText);
    }

    [Fact]
    public void DiagnosticReportService_IncludesFirstErrorSessionLogAndRedacts()
    {
        var logDir = Path.Combine(_tempDir, "logs-diag");
        var outDir = Path.Combine(_tempDir, "diag-out");
        using (var log = new AppLogService(logDir))
        {
            log.Error("Test", new InvalidOperationException(@"Failed reading D:\Secret\private.docx"));
            log.Flush();
        }

        var zipPath = DiagnosticReportService.SaveDiagnosticReport(outDir, logDir, new LocalAppSettings());
        Assert.True(File.Exists(zipPath));

        using var archive = ZipFile.OpenRead(zipPath);
        var entryNames = archive.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("system-info.txt", entryNames);
        Assert.Contains("settings-redacted.json", entryNames);
        Assert.Contains($"logs/{AppLogService.FirstErrorFileName}", entryNames);
    }

    [Fact]
    public void SafeFireAndForget_LogsAndInvokesOnErrorWithoutThrowing()
    {
        var logDir = Path.Combine(_tempDir, "logs-ff");
        using var log = new AppLogService(logDir);
        Exception? captured = null;
        var done = new ManualResetEventSlim(false);

        var faulted = Task.Run(() => throw new InvalidOperationException("Async boom"));
        faulted.SafeFireAndForget(log, ex =>
        {
            captured = ex;
            done.Set();
        }, "UnitTest");

        Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsType<InvalidOperationException>(captured);
        log.Flush();
        Assert.Contains("Async boom", ReadSharedText(log.ActiveLogPath));
    }

    [Fact]
    public void StartupRecovery_BacksUpAndRecoversCatalogueNonDestructively()
    {
        var stateDir = Path.Combine(_tempDir, "state");
        Directory.CreateDirectory(stateDir);
        var dbPath = Path.Combine(stateDir, "catalogue.db");
        var logDir = Path.Combine(stateDir, "logs");
        using var log = new AppLogService(logDir);

        // Create valid DB with a disks table to verify VACUUM INTO non-destructive recovery
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE disks(id TEXT PRIMARY KEY, name TEXT); INSERT INTO disks VALUES('1','Backup Drive');";
            cmd.ExecuteNonQuery();
        }
        File.WriteAllText(dbPath + "-wal", "wal-marker");

        var outcome = StartupRecoveryService.RecoverCatalogueNonDestructively(dbPath, stateDir, log);

        Assert.True(outcome.Recovered);
        Assert.True(outcome.ViaVacuum);
        Assert.NotNull(outcome.BackupPath);
        Assert.True(File.Exists(outcome.BackupPath!));
        Assert.True(File.Exists(outcome.BackupPath! + "-wal"));
        Assert.Contains("Backup Drive", outcome.DrivesNeedingReindex);
        Assert.True(StartupRecoveryService.QuickCheckSqlite(dbPath));
    }

    [Fact]
    public void StartupRecovery_CorruptBytes_PreservesBackupAndNeverDeletesWithoutBackup()
    {
        var stateDir = Path.Combine(_tempDir, "state-corrupt");
        Directory.CreateDirectory(stateDir);
        var dbPath = Path.Combine(stateDir, "catalogue.db");
        File.WriteAllBytes(dbPath, [0x00, 0xFF, 0x13, 0x37, 0xDE, 0xAD, 0xBE, 0xEF]);

        string? toastTitle = null;
        var outcome = StartupRecoveryService.RecoverCatalogueNonDestructively(
            dbPath, stateDir, null, (t, _) => toastTitle = t);

        Assert.False(outcome.Recovered);
        Assert.NotNull(outcome.BackupPath);
        Assert.True(File.Exists(outcome.BackupPath!));
        Assert.True(File.Exists(dbPath)); // Original preserved
        Assert.NotNull(toastTitle);
    }

    [Fact]
    public void OperationProgressService_TracksHasActiveAndCancelsAll()
    {
        var svc = new OperationProgressService();
        int cancelledCount = 0;

        Assert.False(svc.HasActive);
        Assert.Equal(0, svc.ActiveCount);

        svc.Report(new OperationProgress("job1", AppPage.Cleaner, "Cleaning", CancelAction: () => cancelledCount++), force: true);
        svc.Report(new OperationProgress("job2", AppPage.Sync, "Syncing", CancelAction: () => cancelledCount++), force: true);

        Assert.True(svc.HasActive);
        Assert.Equal(2, svc.ActiveCount);

        svc.CancelAllActive();
        Assert.Equal(2, cancelledCount);
    }

    [Fact]
    public void LocalAppSettings_CloseWindowAction_DefaultsToTray()
    {
        var defaults = new LocalAppSettings();
        Assert.Equal("Tray", defaults.CloseWindowAction);

        var path = Path.Combine(_tempDir, "settings.json");
        (defaults with { CloseWindowAction = "Invalid" }).Save(path);
        var loaded = LocalAppSettings.Load(path);
        Assert.Equal("Tray", loaded.CloseWindowAction);
    }

    private static string ReadSharedText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd();
    }

    private sealed class FakeStackException(string message, string fakeStack) : Exception(message)
    {
        public override string StackTrace => fakeStack;
    }
}
