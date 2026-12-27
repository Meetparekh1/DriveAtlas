using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Views;
using SmartDiskHub.Domain.Safety;
using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Phase9VerificationTests : IDisposable
{
    private static readonly object WpfAppLock = new();
    private readonly string _tempDir;
    private readonly string _fakeProfile;
    private readonly PathSafetyGuard _realGuard;

    public Phase9VerificationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sdh-phase9-{Guid.NewGuid():N}");
        _fakeProfile = Path.Combine(Path.GetPathRoot(_tempDir) ?? @"C:\", "sdh-p9-profile", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var configPath = Path.Combine(AppContext.BaseDirectory, "config", "safety-rules.json");
        Assert.True(File.Exists(configPath), $"safety-rules.json missing at {configPath}");

        _realGuard = PathSafetyGuard.LoadFromFile(
            configPath,
            userProfileOverride: _fakeProfile,
            extraAllowedUserRoots:
            [
                Path.GetTempPath(),
                Path.Combine(_fakeProfile, "AppData", "Local", "Temp")
            ]);
        Assert.False(_realGuard.IsFailClosed);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { /* best effort */ }
    }

    [Fact]
    public void PathSafetyGuard_BlocksDocumentsReportBak_InAutoCleaner()
    {
        var reportBak = Path.Combine(_fakeProfile, "Documents", "report.bak");
        var decision = _realGuard.Check(reportBak, DeletionScope.AutoCleaner);

        Assert.False(decision.IsAllowed);
        Assert.Equal(SafetyReasonCode.AutoCleanerPersonalFolder, decision.ReasonCode);
    }

    [Fact]
    public async Task PathSafetyGuard_AndCleaner_AllowTempFileOlderThan24Hours()
    {
        var oldTempFile = Path.Combine(_tempDir, "stale-cache.tmp");
        await File.WriteAllTextAsync(oldTempFile, "stale-payload");
        File.SetLastWriteTimeUtc(oldTempFile, DateTime.UtcNow.AddHours(-30));

        var decision = _realGuard.Check(oldTempFile, DeletionScope.AutoCleaner);
        Assert.True(decision.IsAllowed, $"Expected %TEMP% file to be allowed in AutoCleaner, got: {decision.ReasonCode} ({decision.Message})");

        var cleaner = new StorageCleanerService();
        var items = await cleaner.ScanAsync(_tempDir, new CleanerScanOptions(), null, CancellationToken.None);
        Assert.Contains(items, i => i.FullPath == oldTempFile && i.Category == StorageCleanerService.CategoryTempJunk);
    }

    [Fact]
    public async Task AllFiveThemes_LoadAllThirteenPages_WithoutBindingOrResourceErrors()
    {
        string[] themes = ["Dark.xaml", "Light.xaml", "Glass.xaml", "GlassDark.xaml", "HighContrast.xaml"];
        Func<UserControl>[] viewFactories =
        [
            () => new AnalyzerView(),
            () => new CleanerView(),
            () => new CompareView(),
            () => new DrivesView(),
            () => new DuplicatesView(),
            () => new HealthView(),
            () => new LockView(),
            () => new OverviewView(),
            () => new SearchView(),
            () => new SettingsView(),
            () => new SyncView(),
            () => new ThemeLabView(),
            () => new TransfersView()
        ];

        var traceErrors = new List<string>();
        Exception? fatalError = null;
        var tcs = new TaskCompletionSource();

        var thread = new Thread(() =>
        {
            var listener = new CapturingTraceListener(traceErrors);
            var oldBindingLevel = PresentationTraceSources.DataBindingSource.Switch.Level;
            var oldResourceLevel = PresentationTraceSources.ResourceDictionarySource.Switch.Level;

            try
            {
                PresentationTraceSources.Refresh();
                PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
                PresentationTraceSources.ResourceDictionarySource.Switch.Level = SourceLevels.Error;
                PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
                PresentationTraceSources.ResourceDictionarySource.Listeners.Add(listener);

                lock (WpfAppLock)
                {
                    if (System.Windows.Application.Current is null)
                    {
                        try
                        {
                            _ = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                        }
                        catch (InvalidOperationException)
                        {
                            // Another parallel test thread created the Application instance first.
                        }
                    }
                }

                var app = System.Windows.Application.Current!;
                EnsureSharedConverters(app.Resources);
                var originalDictionaries = app.Resources.MergedDictionaries.ToList();

                try
                {
                    foreach (var theme in themes)
                    {
                        app.Resources.MergedDictionaries.Clear();
                        var themeDict = LoadDict($"Themes/{theme}");
                        if (string.Equals(theme, "HighContrast.xaml", StringComparison.OrdinalIgnoreCase))
                            SmartDiskHub.Desktop.Services.ThemeService.PopulateHighContrastColors(themeDict);
                        app.Resources.MergedDictionaries.Add(themeDict);
                        app.Resources.MergedDictionaries.Add(LoadDict("Themes/Tokens.xaml"));
                        app.Resources.MergedDictionaries.Add(LoadDict("Themes/Motion.xaml"));
                        app.Resources.MergedDictionaries.Add(LoadDict("Themes/Icons.xaml"));
                        app.Resources.MergedDictionaries.Add(LoadDict("Themes/Controls.xaml"));

                        foreach (var factory in viewFactories)
                        {
                            var view = factory();
                            view.Measure(new Size(1280, 800));
                            view.Arrange(new Rect(0, 0, 1280, 800));
                            view.UpdateLayout();

                            var errorCountBefore = traceErrors.Count;
                            // Force evaluation of any DynamicResource / binding errors present at load time.
                            if (errorCountBefore != traceErrors.Count)
                            {
                                traceErrors.Add($"Context: theme={theme}, view={view.GetType().Name}");
                            }
                        }
                    }
                }
                finally
                {
                    app.Resources.MergedDictionaries.Clear();
                    foreach (var dict in originalDictionaries)
                        app.Resources.MergedDictionaries.Add(dict);
                }
            }
            catch (Exception ex)
            {
                fatalError = ex;
            }
            finally
            {
                PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
                PresentationTraceSources.ResourceDictionarySource.Listeners.Remove(listener);
                PresentationTraceSources.DataBindingSource.Switch.Level = oldBindingLevel;
                PresentationTraceSources.ResourceDictionarySource.Switch.Level = oldResourceLevel;
                tcs.SetResult();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await tcs.Task;
        thread.Join(TimeSpan.FromSeconds(30));

        Assert.Null(fatalError);
        Assert.True(traceErrors.Count == 0,
            "WPF PresentationTraceSources reported binding/resource errors:\n" + string.Join("\n", traceErrors));
    }

    private static ResourceDictionary LoadDict(string relativeUri) =>
        new()
        {
            Source = new Uri($"pack://application:,,,/SmartDiskHub;component/{relativeUri}", UriKind.Absolute)
        };

    private static void EnsureSharedConverters(ResourceDictionary resources)
    {
        AddIfMissing(resources, "BooleanToVisibilityConverter", new BooleanToVisibilityConverter());
        AddIfMissing(resources, "BoolToVisibilityConverter", new BoolToVisibilityConverter());
        AddIfMissing(resources, "NullToCollapsedConverter", new NullToCollapsedConverter());
        AddIfMissing(resources, "EqualityToTagConverter", new EqualityToTagConverter());
        AddIfMissing(resources, "EqualityToBoolConverter", new EqualityToBoolConverter());
        AddIfMissing(resources, "CountToVisibilityConverter", new CountToVisibilityConverter());
        AddIfMissing(resources, "IconGeometryConverter", new IconGeometryConverter());
        AddIfMissing(resources, "SelectedBorderBrushConverter", new SelectedBorderBrushConverter());
        AddIfMissing(resources, "DeltaToneBrushConverter", new DeltaToneBrushConverter());
        AddIfMissing(resources, "RunStripBrushConverter", new RunStripBrushConverter());
        AddIfMissing(resources, "HexStringToBrushConverter", new HexStringToBrushConverter());
    }

    private static void AddIfMissing(ResourceDictionary resources, string key, object value)
    {
        if (!resources.Contains(key))
            resources[key] = value;
    }

    private sealed class CapturingTraceListener(List<string> sink) : TraceListener
    {
        private readonly object _gate = new();

        public override void Write(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            lock (_gate) sink.Add(message.Trim());
        }

        public override void WriteLine(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            lock (_gate) sink.Add(message.Trim());
        }
    }
}
