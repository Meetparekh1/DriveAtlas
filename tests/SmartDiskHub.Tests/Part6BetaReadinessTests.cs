using System.IO;
using System.IO.Compression;
using SmartDiskHub.Desktop;
using SmartDiskHub.Desktop.Services;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Part6BetaReadinessTests : IDisposable
{
    private readonly string _root;

    public Part6BetaReadinessTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "sdh-part6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Version_IsBeta090()
    {
        var ver = DiagnosticReportService.GetAppVersion();
        Assert.StartsWith("0.9.0-beta.1", ver, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RecommendedPerformanceMode_SelectsLowFor8GbOrLess_AndBalancedAbove()
    {
        Assert.Equal("Low", PerformanceProfile.RecommendedForSystem(8L * 1024 * 1024 * 1024).ToString());
        Assert.Equal("Low", PerformanceProfile.RecommendedForSystem(4L * 1024 * 1024 * 1024).ToString());
        Assert.Equal("Balanced", PerformanceProfile.RecommendedForSystem(16L * 1024 * 1024 * 1024).ToString());
    }

    [Fact]
    public void Redaction_StripsFullPathsFilenamesAndAccountName()
    {
        var secretPath = @"D:\Confidential\Taxes\2025_Return.pdf";
        var redacted = AppLogService.RedactPath(secretPath);

        Assert.StartsWith(@"D:\…\", redacted);
        Assert.EndsWith(".pdf", redacted);
        Assert.DoesNotContain("Confidential", redacted);
        Assert.DoesNotContain("2025_Return", redacted);

        var line = AppLogService.Redact($"User {Environment.UserName} opened {secretPath}");
        Assert.DoesNotContain("Confidential", line);
        Assert.DoesNotContain("2025_Return", line);
        if (!string.IsNullOrWhiteSpace(Environment.UserName) && Environment.UserName.Length >= 2)
            Assert.DoesNotContain(Environment.UserName, line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DiagnosticReport_RedactsLogsSettingsAndPin()
    {
        var logDir = Path.Combine(_root, "logs");
        var outDir = Path.Combine(_root, "desktop");
        var log = new AppLogService(logDir);
        log.Info("Test", @"Indexed D:\PrivateFolder\secret_doc.docx");

        var settings = new LocalAppSettings
        {
            BackgroundImage = @"C:\Users\Test\Pictures\family_photo.jpg",
            PasswordHash = "SUPER_SECRET_HASH",
            Salt = "SUPER_SECRET_SALT"
        };

        var zipPath = DiagnosticReportService.SaveDiagnosticReport(outDir, logDir, settings);
        Assert.True(File.Exists(zipPath));

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            Assert.DoesNotContain("SUPER_SECRET_HASH", text);
            Assert.DoesNotContain("SUPER_SECRET_SALT", text);
            Assert.DoesNotContain("family_photo", text);
            Assert.DoesNotContain("secret_doc", text);
            Assert.DoesNotContain("PrivateFolder", text);
        }
    }

    [Fact]
    public async Task StartupRecovery_DetectsUncleanShutdown_BacksUpCorruptHubState_AndReconcilesDeletes()
    {
        var stateDir = Path.Combine(_root, "state");
        Directory.CreateDirectory(stateDir);
        var catDb = Path.Combine(stateDir, "catalogue.db");
        var hubDb = Path.Combine(stateDir, "hub-state.db");

        // Simulate kill-during-index: unclean marker + corrupt catalogue.db + corrupt hub-state.db
        StartupRecoveryService.MarkSessionStarted(stateDir);
        Assert.True(StartupRecoveryService.HasUncleanShutdownMarker(stateDir));

        await File.WriteAllBytesAsync(catDb, [1, 2, 3, 4, 5, 6, 7, 8]); // corrupt sqlite
        await File.WriteAllBytesAsync(hubDb, [9, 8, 7, 6, 5, 4, 3, 2]); // corrupt sqlite

        var stateStore = new LocalStateStore(catDb);
        var report = await StartupRecoveryService.RunStartupChecksAsync(catDb, hubDb, stateDir, stateStore, null, null);

        Assert.True(report.HadUncleanShutdown);
        Assert.NotNull(report.CatalogueBackupPath);
        Assert.True(File.Exists(report.CatalogueBackupPath));
        Assert.True(File.Exists(catDb)); // Non-destructive recovery never deletes catalogue.db
        Assert.True(report.HubStateCorrupt);
        Assert.NotNull(report.HubStateBackupPath);
        Assert.True(File.Exists(report.HubStateBackupPath));

        // Clean exit removes running.lock
        StartupRecoveryService.MarkSessionCleanExit(stateDir);
        Assert.False(StartupRecoveryService.HasUncleanShutdownMarker(stateDir));
    }

    [Fact]
    public async Task KillDuringDelete_ReconcilesPendingAndSentRows()
    {
        var catDb = Path.Combine(_root, "cat-reconcile.db");
        var stateStore = new LocalStateStore(catDb);

        var stillExists = Path.Combine(_root, "still-here.txt");
        await File.WriteAllTextAsync(stillExists, "keep");
        var alreadyGone = Path.Combine(_root, "already-deleted.txt");

        var idKeep = await stateStore.BeginDeleteIntentAsync(stillExists, 4, 123, "Duplicates");
        var idGone = await stateStore.BeginDeleteIntentAsync(alreadyGone, 100, 456, "Duplicates");
        await stateStore.MarkDeleteSentAsync(idGone);

        int reconciled = await stateStore.ReconcilePendingDeletesAsync();
        Assert.Equal(2, reconciled);

        var loaded = await stateStore.LoadDeletedAsync(50);
        Assert.Contains(loaded, d => d.FullPath == alreadyGone);
        Assert.DoesNotContain(loaded, d => d.FullPath == stillExists);
    }
}
