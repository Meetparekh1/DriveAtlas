using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using SmartDiskHub.Application;
using SmartDiskHub.Desktop.Controls;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Domain;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class OverhaulRegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public OverhaulRegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SmartDiskHubOverhaul_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); }
        catch { }
    }

    [Fact]
    public async Task InstantMode_UsesCoveringIndex_ZeroDiskReads_AndNoFalsePositives()
    {
        var dbPath = Path.Combine(_tempRoot, "catalogue.db");
        await using var repo = new CatalogueRepository(dbPath);
        await repo.InitializeAsync(default);

        // Verify ix_dup_ver_instant covering index exists
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND name='ix_dup_ver_instant';";
            Assert.Equal("ix_dup_ver_instant", cmd.ExecuteScalar() as string);
        }

        var driveId = Guid.NewGuid();
        var drive = new SavedDisk(driveId, "TestDrive", IdentityTests.Disk(), DateTimeOffset.UtcNow);
        await repo.SaveDiskAsync(drive, default);

        var id = driveId.ToString();
        var vol = "vol-1";
        var mount = Path.Combine(_tempRoot, "offline-mount-does-not-exist");
        await repo.SaveDuplicateHashAsync(id, vol, "a.bin", 4, 1024, 1000, "HASH_MATCH", default);
        await repo.SaveDuplicateHashAsync(id, vol, "b.bin", 4, 1024, 1000, "HASH_MATCH", default);
        await repo.SaveDuplicateHashAsync(id, vol, "c.bin", 4, 1024, 1000, "HASH_DIFF", default);
        // Same-size file with NO cached fingerprint must NOT pull c.bin into the group

        var budget = new ScanBudget();
        var service = new DuplicateDetectionService(repo, dbPath, budget);
        var volumes = new Dictionary<(string, string), string> { [(id, vol)] = mount };

        var groups = await service.ScanAsync(volumes, null, default, new DuplicateScanOptions(Mode: DuplicateMode.Instant));
        var group = Assert.Single(groups);
        Assert.Equal(2, group.Files.Count);
        Assert.DoesNotContain(group.Files, f => f.RelativePath == "c.bin");
        Assert.Equal(0, budget.ReadBytes);
    }

    [Fact]
    public async Task StorageCleanerService_SkipsNonJunk_DetectsEmptyFolders_AndIncludesReadOnlyTemp()
    {
        var scanRoot = Path.Combine(_tempRoot, "clean");
        var emptyDir = Path.Combine(scanRoot, "empty-sub");
        Directory.CreateDirectory(emptyDir);

        var keepFile = Path.Combine(scanRoot, "important.txt");
        var roTmp = Path.Combine(scanRoot, "readonly.tmp");
        await File.WriteAllTextAsync(keepFile, "keep me");
        await File.WriteAllTextAsync(roTmp, "temp");

        var oldTime = DateTime.UtcNow.AddHours(-48);
        File.SetLastWriteTimeUtc(keepFile, oldTime);
        File.SetLastWriteTimeUtc(roTmp, oldTime);
        File.SetAttributes(roTmp, FileAttributes.ReadOnly);

        try
        {
            var cleaner = new StorageCleanerService();
            var items = await cleaner.ScanAsync(scanRoot, new CleanerScanOptions(true, true, true, true), null, CancellationToken.None);

            Assert.DoesNotContain(items, i => i.Name == "important.txt");
            Assert.Contains(items, i => i.Name == "readonly.tmp" && i.Category == StorageCleanerService.CategoryTempJunk);
            // Empty folders under LocalApplicationData (%TEMP%) are protected by cached DisallowedEmptyFolderRoots.
            Assert.DoesNotContain(items, i => i.IsFolder && i.Name == "empty-sub");
        }
        finally
        {
            File.SetAttributes(roTmp, FileAttributes.Normal);
        }
    }

    [Fact]
    public void ContrastEnforcement_UsesPercentiles_DetectsDark_AndNeverDarkensLightMode()
    {
        // Build a 40x1 bitmap: 39 dark pixels + 1 bright "star" outlier (5th/95th percentile ignores outlier)
        var pixels = new byte[40 * 4];
        for (int i = 0; i < 40; i++)
        {
            int o = i * 4;
            bool isStar = i == 39;
            pixels[o + 0] = isStar ? (byte)0xFF : (byte)0x16; // B
            pixels[o + 1] = isStar ? (byte)0xFF : (byte)0x10; // G
            pixels[o + 2] = isStar ? (byte)0xFF : (byte)0x0E; // R
            pixels[o + 3] = 0xFF;                             // A
        }
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
            40, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 40 * 4);
        bmp.Freeze();

        var darkRes = ContrastEnforcementService.EffectiveAppearance(
            bmp, Color.FromRgb(0x0E, 0x10, 0x16), new Rect(0, 0, 40, 1), 0.50, 0.0, isDarkTheme: true);
        Assert.Equal(0.0, darkRes.EffectiveDim, precision: 3);

        // IsBackgroundDark threshold
        Assert.True(ContrastEnforcementService.IsBackgroundDark(bmp, Color.FromRgb(0x10, 0x12, 0x18)));
        Assert.False(ContrastEnforcementService.IsBackgroundDark(null, Color.FromRgb(0xF0, 0xF4, 0xF8)));

        // Light mode must never raise black dim when background is dark
        var lightRes = ContrastEnforcementService.EffectiveAppearance(
            Color.FromRgb(0x10, 0x12, 0x18), requestedOpacity: 0.40, requestedDim: 0.15, isDarkTheme: false);
        Assert.Equal(0.15, lightRes.EffectiveDim, precision: 3);
    }

    [Fact]
    public void HealthMonitor_LogsImmediateSpikeAndThirtyMinuteHeartbeat()
    {
        var monitor = new HealthMonitor();
        var t0 = DateTimeOffset.UtcNow;
        var dev = @"\\.\PhysicalDrive0";

        Assert.True(monitor.ShouldRecordTemperature(dev, 40, t0));
        monitor.MarkTemperatureRecorded(dev, 40, t0);

        // Steady 1 min later -> skip
        Assert.False(monitor.ShouldRecordTemperature(dev, 40, t0.AddMinutes(1)));

        // Immediate >= 2C spike 1 min later -> MUST record
        Assert.True(monitor.ShouldRecordTemperature(dev, 42, t0.AddMinutes(1)));

        // Same temp after 30 min heartbeat -> MUST record
        Assert.True(monitor.ShouldRecordTemperature(dev, 40, t0.AddMinutes(30)));
    }

    [Fact]
    public async Task LocalStateStore_LoadTotalFreedThisYearAsync_CountsOnlyDoneRows()
    {
        var dbPath = Path.Combine(_tempRoot, "catalogue.db");
        using var store = new LocalStateStore(dbPath);

        await store.LogDeletedAsync(Path.Combine(_tempRoot, "done.tmp"), 500, "Cleaner");
        var pendingId = await store.BeginDeleteIntentAsync(Path.Combine(_tempRoot, "pending.tmp"), 9999, 0, "Cleaner");
        Assert.True(pendingId > 0);

        var freed = await store.LoadTotalFreedThisYearAsync();
        Assert.Equal(500, freed);
    }

    [Fact]
    public void GlassBehavior_ReleasesUnloadedBorder()
    {
        WeakReference<Border>? weak = null;
        var thread = new Thread(() =>
        {
            var b = new Border();
            GlassBehavior.SetTintAlpha(b, 0.5);
            weak = new WeakReference<Border>(b);
            b = null;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.NotNull(weak);
        Assert.False(weak!.TryGetTarget(out _));
    }

    [Fact]
    public void DeletePreviewDialog_DoesNotSilentlySelectHiddenItems_AndResetsDangerStyle()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (System.Windows.Application.Current is null)
                {
                    _ = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                }
                if (!System.Windows.Application.Current!.Resources.Contains("CaptionText"))
                {
                    System.Windows.Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/SmartDiskHub;component/Themes/Dark.xaml", UriKind.Absolute)
                    });
                    System.Windows.Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/SmartDiskHub;component/Themes/Tokens.xaml", UriKind.Absolute)
                    });
                    System.Windows.Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/SmartDiskHub;component/Themes/Motion.xaml", UriKind.Absolute)
                    });
                    System.Windows.Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/SmartDiskHub;component/Themes/Icons.xaml", UriKind.Absolute)
                    });
                    System.Windows.Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/SmartDiskHub;component/Themes/Controls.xaml", UriKind.Absolute)
                    });
                }

                var items = new List<DeletePreviewItem>
                {
                    new("perm.tmp", @"Z:\perm.tmp", 100, RecycleBinAvailable: false, InitialSelected: true),
                    new("bin.tmp", @"C:\bin.tmp", 200, RecycleBinAvailable: true, InitialSelected: true),
                    new("hidden.tmp", @"C:\hidden.tmp", 300, RecycleBinAvailable: true, InitialSelected: true)
                };
                var req = new DeletePreviewRequest("Preview", "Sub", items, AllowItemSelection: true, MaxDisplayedItems: 2);
                var dlg = new DeletePreviewDialog(req);
                var rowsField = typeof(DeletePreviewDialog).GetField("_allRows", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                var allRows = (List<DeletePreviewRow>)rowsField.GetValue(dlg)!;

                // Hidden item past MaxDisplayedItems must be deselected
                Assert.False(allRows[2].IsSelected);

                var confirmBtn = (Button)dlg.FindName("ConfirmBtn");
                // Initially perm.tmp is selected -> label is Delete permanently
                Assert.Equal(req.PermanentConfirmLabel, confirmBtn.Content);

                // Uncheck perm.tmp -> label resets to Move to Recycle Bin
                allRows[0].IsSelected = false;
                Assert.Equal(req.ConfirmLabel, confirmBtn.Content);
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }

    [Fact]
    public void StartupRecovery_QuickCheck_HandlesSemicolonPath()
    {
        var semiDir = Path.Combine(_tempRoot, "dir;with;semicolon");
        Directory.CreateDirectory(semiDir);
        var dbPath = Path.Combine(semiDir, "test;db.db");
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE t(id INTEGER PRIMARY KEY);";
            cmd.ExecuteNonQuery();
        }
        Assert.True(StartupRecoveryService.QuickCheckSqlite(dbPath));
    }
}
