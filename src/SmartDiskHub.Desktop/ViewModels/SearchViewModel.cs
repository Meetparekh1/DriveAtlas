using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed partial class SearchViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _searchCts;
    private int _searchId;
    private string? _searchCursor;
    private IndexedVolumeOption? _browsedVolume;
    private string _browsePath = "";

    public override AppPage Page => AppPage.Search;
    public override string PageTitle => "Deep Search";

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _selectedTab = "All results";
    [ObservableProperty] private string _resultsCountText = "0";
    [ObservableProperty] private string _searchTimeText = "0.00";
    [ObservableProperty] private string _shortQueryHint = "";

    [ObservableProperty] private DriveFilterOption _selectedDrive = new(null, "All drives");
    [ObservableProperty] private string _selectedKind = "All items";
    [ObservableProperty] private string _selectedTypeFilter = "All types";
    [ObservableProperty] private string _selectedSizeFilter = "Any size";
    [ObservableProperty] private string _selectedDateFilter = "Any date";
    [ObservableProperty] private string _selectedAvailabilityFilter = "Any availability";
    [ObservableProperty] private string _selectedSortOrder = "Best match";
    [ObservableProperty] private bool _matchInFolderNames;
    [ObservableProperty] private bool _canLoadMore;
    [ObservableProperty] private bool _canBrowseUp;

    [ObservableProperty] private CatalogueResultViewModel? _selectedItem;
    [ObservableProperty] private PreviewKind _previewKind = PreviewKind.None;
    [ObservableProperty] private ImageSource? _previewImage;
    [ObservableProperty] private string? _previewText;
    [ObservableProperty] private string _previewBadge = "";
    [ObservableProperty] private string _previewSubtitle = "";
    [ObservableProperty] private bool _previewLoading;
    [ObservableProperty] private bool _showTilePreview;
    [ObservableProperty] private bool _showImagePreview;
    [ObservableProperty] private bool _showTextPreview;

    public ObservableCollection<CatalogueResultViewModel> Results { get; } = [];
    public ObservableCollection<DriveFilterOption> SearchDrives { get; } = [new(null, "All drives")];

    public IReadOnlyList<string> KindFilters { get; } = ["All items", "Files", "Folders", "Skipped"];
    public IReadOnlyList<string> TypeFilters { get; } = ["All types", "Videos", "Photos", "Audio", "Documents", "Archives", "Code"];
    public IReadOnlyList<string> SizeFilters { get; } = ["Any size", "Empty", "Up to 1 MB", "1 MB to 1 GB", "Over 1 GB"];
    public IReadOnlyList<string> DateFilters { get; } = ["Any date", "Last 7 days", "Last 30 days", "Last year"];
    public IReadOnlyList<string> AvailabilityFilters { get; } = ["Any availability", "Online", "Offline"];

    public IRelayCommand<string> SetTabCommand { get; }
    public IAsyncRelayCommand RunSearchCommand { get; }
    public IRelayCommand OpenFileCommand { get; }
    public IRelayCommand ShowInFolderCommand { get; }
    public IAsyncRelayCommand ExportCommand { get; }
    public IAsyncRelayCommand LoadMoreCommand { get; }
    public IAsyncRelayCommand BrowseRootCommand { get; }
    public IAsyncRelayCommand BrowseUpCommand { get; }

    public SearchViewModel(AppWorkspace ws)
    {
        _ws = ws;
        SetTabCommand = new RelayCommand<string>(async t =>
        {
            if (string.IsNullOrWhiteSpace(t)) return;
            SelectedTab = t;
            SelectedTypeFilter = t switch
            {
                "Documents" => TypeFilters.FirstOrDefault(x => x.Contains("Document", StringComparison.OrdinalIgnoreCase)) ?? TypeFilters[0],
                "Images" => TypeFilters.FirstOrDefault(x => x.Contains("Photo", StringComparison.OrdinalIgnoreCase) || x.Contains("Image", StringComparison.OrdinalIgnoreCase)) ?? TypeFilters[0],
                "Code" => TypeFilters.FirstOrDefault(x => x.Contains("Code", StringComparison.OrdinalIgnoreCase)) ?? TypeFilters[0],
                "Archives" => TypeFilters.FirstOrDefault(x => x.Contains("Archive", StringComparison.OrdinalIgnoreCase)) ?? TypeFilters[0],
                _ => TypeFilters[0]
            };
            await ExecuteTimedSearchAsync();
        });
        RunSearchCommand = new AsyncRelayCommand(ExecuteTimedSearchAsync);
        OpenFileCommand = new RelayCommand(OpenSelectedFile);
        ShowInFolderCommand = new RelayCommand(RevealSelectedFile);
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        LoadMoreCommand = new AsyncRelayCommand(LoadMoreAsync, () => CanLoadMore);
        BrowseRootCommand = new AsyncRelayCommand(BrowseRootAsync);
        BrowseUpCommand = new AsyncRelayCommand(BrowseUpAsync, () => CanBrowseUp);

        TopBarActions.Add(new("Export", "IconDownload", ExportCommand));

        _ws.Messenger.Register<SearchViewModel, SearchJumpMessage>(this, (r, msg) =>
        {
            r.SearchText = msg.Query;
            _ = r.ExecuteTimedSearchAsync();
        });

        _ws.Messenger.Register<SearchViewModel, DriveScopeChangedMessage>(this, (r, msg) =>
        {
            r.RefreshDriveOptions();
            r.SelectedDrive = msg.DriveId is null
                ? r.SearchDrives[0]
                : r.SearchDrives.FirstOrDefault(d => d.Id == msg.DriveId) ?? r.SearchDrives[0];
        });

        _ws.Messenger.Register<SearchViewModel, DrivesUpdatedMessage>(this, (r, _) => r.RefreshDriveOptions());

        RefreshDriveOptions();
    }

    private void RefreshDriveOptions()
    {
        var prevId = SelectedDrive?.Id;
        SearchDrives.Clear();
        SearchDrives.Add(new(null, "All drives"));
        foreach (var vol in _ws.Catalogue.Rows.Where(r => r.Source.Saved is not null).OrderBy(r => r.Title))
            SearchDrives.Add(new(vol.Source.Saved!.Id, vol.Title));
        SelectedDrive = SearchDrives.FirstOrDefault(d => d.Id == prevId) ?? SearchDrives[0];
    }

    public override void OnNavigatedTo(string? parameter = null)
    {
        RefreshDriveOptions();
        if (!string.IsNullOrWhiteSpace(parameter))
        {
            if (parameter.StartsWith("browse:", StringComparison.Ordinal) && parameter.Split(':') is [_, var driveStr, var volKey] && Guid.TryParse(driveStr, out var driveId))
            {
                var vol = _ws.Catalogue.BrowseVolumes.FirstOrDefault(v => v.Volume.DriveId == driveId && v.Volume.VolumeKey == volKey);
                if (vol is not null) _ = LoadBrowseAsync(vol, "");
                return;
            }
            SearchText = parameter;
            _ = ExecuteTimedSearchAsync();
        }
        ResultsCountText = Results.Count.ToString("N0");
    }

    public override void OnNavigatedFrom()
    {
        _previewCts?.Cancel();
        _searchCts?.Cancel();
        base.OnNavigatedFrom();
    }

    public override void OnEvictedFromCache()
    {
        _ws.Messenger.UnregisterAll(this);
        _previewCts?.Cancel();
        _searchCts?.Cancel();
        base.OnEvictedFromCache();
        Results.Clear();
        PreviewImage = null;
        PreviewText = null;
        SelectedItem = null;
        _searchCursor = null;
        CanLoadMore = false;
    }

    partial void OnMatchInFolderNamesChanged(bool value)
    {
        if (!string.IsNullOrWhiteSpace(SearchText))
            ExecuteTimedSearchAsync().SafeFireAndForget(context: "SearchFolderToggle");
    }

    partial void OnSelectedItemChanged(CatalogueResultViewModel? value) => _ = LoadPreviewAsync(value);

    private async Task ExecuteTimedSearchAsync()
    {
        if (!_ws.Catalogue.IsInitialized) return;
        var myId = Interlocked.Increment(ref _searchId);
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_ws.Catalogue.LifetimeToken);
        _searchCts = cts;
        var token = cts.Token;

        var queryLen = (SearchText ?? "").Trim().Length;
        ShortQueryHint = queryLen is > 0 and < 3
            ? "Type 3+ characters to match anywhere inside filenames (currently matching name prefixes)."
            : "";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        IsLoading = true;
        using var delayTimer = new Timer(_ => System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _searchId) == myId && IsLoading)
                _ws.Progress.Report(new OperationProgress("search", AppPage.Search, "Searching catalogue…", CancelAction: () => _searchCts?.Cancel()), force: true);
        }), null, 300, Timeout.Infinite);
        try
        {
            var pageLimit = PerformanceProfile.Parse(_ws.Settings.PerformanceMode).SearchPageSize;
            var nameOnlyQuery = CreateSearchQuery(pageLimit) with { MatchInFolderNames = false };
            var page = await _ws.Catalogue.Repository.SearchPageAsync(nameOnlyQuery, null, token);
            if (token.IsCancellationRequested || Volatile.Read(ref _searchId) != myId) return;

            _browsedVolume = null;
            _browsePath = "";
            CanBrowseUp = false;
            Results.Clear();
            AddResults(page.Items);
            _searchCursor = page.NextCursor;
            CanLoadMore = _searchCursor is not null;
            LoadMoreCommand.NotifyCanExecuteChanged();
            ResultsCountText = Results.Count.ToString("N0");
            SelectedItem = Results.FirstOrDefault();

            // 8.5: When folder-name matching is opted in, run name-only first for instant results, then widen.
            if (MatchInFolderNames && queryLen >= 3)
            {
                var fullQuery = CreateSearchQuery(pageLimit) with { MatchInFolderNames = true };
                var fullPage = await _ws.Catalogue.Repository.SearchPageAsync(fullQuery, null, token);
                if (token.IsCancellationRequested || Volatile.Read(ref _searchId) != myId) return;

                Results.Clear();
                AddResults(fullPage.Items);
                _searchCursor = fullPage.NextCursor;
                CanLoadMore = _searchCursor is not null;
                LoadMoreCommand.NotifyCanExecuteChanged();
                ResultsCountText = Results.Count.ToString("N0");
                SelectedItem = Results.FirstOrDefault();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _searchId) == myId)
                _ws.Toasts.Show("Search failed", ex.Message, "warn");
        }
        finally
        {
            // 8.6: Only the newest search may clear IsLoading or complete the progress strip.
            if (Volatile.Read(ref _searchId) == myId)
            {
                _ws.Progress.Complete("search");
                sw.Stop();
                SearchTimeText = $"{sw.Elapsed.TotalSeconds:F2}";
                IsLoading = false;
            }
        }
    }

    private async Task LoadMoreAsync()
    {
        if (!_ws.Catalogue.IsInitialized || IsLoading || !CanLoadMore || _searchCursor is not { } cursor) return;
        var myId = Interlocked.Increment(ref _searchId);
        var cts = _searchCts ?? CancellationTokenSource.CreateLinkedTokenSource(_ws.Catalogue.LifetimeToken);
        var token = cts.Token;
        IsLoading = true;
        try
        {
            var pageLimit = PerformanceProfile.Parse(_ws.Settings.PerformanceMode).SearchPageSize;
            var query = CreateSearchQuery(pageLimit);
            var page = await _ws.Catalogue.Repository.SearchPageAsync(query, cursor, token);
            if (token.IsCancellationRequested || Volatile.Read(ref _searchId) != myId) return;
            AddResults(page.Items);
            _searchCursor = page.NextCursor;
            CanLoadMore = _searchCursor is not null;
            LoadMoreCommand.NotifyCanExecuteChanged();
            ResultsCountText = Results.Count.ToString("N0");
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (Volatile.Read(ref _searchId) == myId)
                IsLoading = false;
        }
    }

    private async Task BrowseRootAsync()
    {
        var vol = _browsedVolume ?? _ws.Catalogue.BrowseVolumes.FirstOrDefault(v => SelectedDrive.Id is null || v.Volume.DriveId == SelectedDrive.Id);
        if (vol is not null) await LoadBrowseAsync(vol, "");
    }

    private async Task BrowseUpAsync()
    {
        if (!CanBrowseUp || _browsedVolume is null) return;
        var parent = Path.GetDirectoryName(_browsePath)?.Replace('\\', '/') ?? "";
        await LoadBrowseAsync(_browsedVolume, parent);
    }

    private async Task LoadBrowseAsync(IndexedVolumeOption target, string path)
    {
        var myId = Interlocked.Increment(ref _searchId);
        _searchCts?.Cancel();
        _searchCts = CancellationTokenSource.CreateLinkedTokenSource(_ws.Catalogue.LifetimeToken);
        var token = _searchCts.Token;
        IsLoading = true;
        try
        {
            var items = await _ws.Catalogue.Repository.BrowseAsync(target.Volume.DriveId, target.Volume.VolumeKey, path, token);
            if (token.IsCancellationRequested || Volatile.Read(ref _searchId) != myId) return;
            _browsedVolume = target;
            _browsePath = path;
            CanBrowseUp = !string.IsNullOrEmpty(path);
            BrowseUpCommand.NotifyCanExecuteChanged();
            _searchCursor = null;
            CanLoadMore = false;
            LoadMoreCommand.NotifyCanExecuteChanged();
            Results.Clear();
            AddResults(items);
            ResultsCountText = Results.Count.ToString("N0");
            SelectedItem = Results.FirstOrDefault();
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (Volatile.Read(ref _searchId) == myId)
                IsLoading = false;
        }
    }

    private void AddResults(IReadOnlyList<CatalogueResult> values)
    {
        var online = _ws.Catalogue.AllDrives.Where(x => x.Online && x.Saved is not null).Select(x => x.Saved!.Id).ToHashSet();
        foreach (var value in values) Results.Add(new(value, online.Contains(value.Entry.DriveId)));
    }

    private CatalogueQuery CreateSearchQuery(int limit)
    {
        CatalogueItemKind? kind = SelectedKind == "Files" ? CatalogueItemKind.File :
            SelectedKind == "Folders" ? CatalogueItemKind.Folder : SelectedKind == "Skipped" ? CatalogueItemKind.Issue : null;
        const long mb = 1_000_000, gb = 1_000_000_000;
        long? minimum = null, maximum = null;
        switch (SelectedSizeFilter)
        {
            case "Empty": minimum = 0; maximum = 0; break;
            case "Up to 1 MB": maximum = mb; break;
            case "1 MB to 1 GB": minimum = mb; maximum = gb; break;
            case "Over 1 GB": minimum = gb + 1; break;
        }
        bool? online = SelectedAvailabilityFilter switch { "Online" => true, "Offline" => false, _ => null };
        var onlineDrives = _ws.Catalogue.AllDrives.Where(x => x.Online && x.Saved is not null).Select(x => x.Saved!.Id).ToHashSet();
        IReadOnlyList<string>? extensions = SelectedTypeFilter switch
        {
            "Videos" => ["mp4", "mkv", "avi", "mov", "wmv", "webm", "flv", "m4v"],
            "Photos" => ["jpg", "jpeg", "png", "gif", "webp", "bmp", "tiff", "heic", "raw", "cr2", "nef", "arw", "dng", "psd", "psb"],
            "Audio" => ["mp3", "flac", "wav", "aac", "ogg", "m4a", "wma", "opus"],
            "Documents" => ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md", "csv", "rtf"],
            "Archives" => ["zip", "rar", "7z", "tar", "gz", "bz2", "xz", "iso"],
            "Code" => ["cs", "js", "ts", "tsx", "jsx", "py", "java", "cpp", "c", "h", "go", "rs", "json", "xml", "yaml", "yml", "sql", "html", "css"],
            _ => null
        };
        long? modifiedAfter = SelectedDateFilter switch
        {
            "Last 7 days" => DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeSeconds(),
            "Last 30 days" => DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds(),
            "Last year" => DateTimeOffset.UtcNow.AddYears(-1).ToUnixTimeSeconds(),
            _ => null
        };
        var sort = SelectedSortOrder switch
        {
            "Largest first" => CatalogueSortOrder.SizeDesc,
            "Newest first" => CatalogueSortOrder.ModifiedDesc,
            "Name A–Z" => CatalogueSortOrder.NameAsc,
            _ => CatalogueSortOrder.Relevance
        };
        return new(SearchText.Trim(), kind, SelectedDrive?.Id, limit, minimum, maximum, online, onlineDrives, extensions, modifiedAfter, sort, Interactive: true, MatchInFolderNames: MatchInFolderNames);
    }

    private string? ResolveFullPath(CatalogueResultViewModel item)
    {
        if (string.IsNullOrWhiteSpace(item.Source.LastMountPoint)) return null;
        return Path.Combine(item.Source.LastMountPoint,
            item.Source.Entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
    }

    private async Task LoadPreviewAsync(CatalogueResultViewModel? item)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;

        PreviewImage = null;
        PreviewText = null;
        ShowTilePreview = ShowImagePreview = ShowTextPreview = false;

        if (item is null) { PreviewKind = PreviewKind.None; PreviewBadge = ""; return; }

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        PreviewLoading = true;
        var fullPath = ResolveFullPath(item);
        PreviewSubtitle = item.Online ? "Connected" : "Drive not connected";

        try
        {
            var result = await ShellPreviewService.LoadAsync(fullPath, item.Online, item.IsFolder, cts.Token);
            if (cts.IsCancellationRequested) return;
            PreviewKind = result.Kind;
            PreviewBadge = result.Label;
            if (result.Kind is PreviewKind.Image or PreviewKind.Thumbnail)
            {
                PreviewImage = result.Image;
                ShowImagePreview = true;
            }
            else if (result.Kind == PreviewKind.Text)
            {
                PreviewText = result.TextContent;
                ShowTextPreview = true;
            }
            else
            {
                PreviewSubtitle = result.Label;
                ShowTilePreview = true;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_previewCts, cts)) PreviewLoading = false;
        }
    }

    private void OpenSelectedFile()
    {
        if (SelectedItem is null) return;
        if (SelectedItem.IsFolder && _browsedVolume is not null)
        {
            _ = LoadBrowseAsync(_browsedVolume, SelectedItem.Source.Entry.RelativePath);
            return;
        }
        var path = ResolveFullPath(SelectedItem);
        if (path is null || !SelectedItem.Online || !File.Exists(path))
        {
            _ws.Toasts.Show("File unavailable", SelectedItem.Online ? "File could not be found on disk." : "Reconnect the drive to open this file.", "warn");
            return;
        }
        var ext = Path.GetExtension(path);
        if (DangerousLaunchExtensions.Contains(ext))
        {
            var answer = System.Windows.MessageBox.Show(
                $"'{Path.GetFileName(path)}' is an executable or script file ({ext}).\n\nAre you sure you want to open it?",
                "Confirm Launch",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No);
            if (answer != System.Windows.MessageBoxResult.Yes) return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { _ws.Toasts.Show("Open failed", ex.Message, "error"); }
    }

    private static readonly HashSet<string> DangerousLaunchExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".wsh", ".hta", ".msi", ".msp", ".scr",
        ".lnk", ".pif", ".reg", ".cpl"
    };

    private void RevealSelectedFile()
    {
        if (SelectedItem is null) return;
        var path = ResolveFullPath(SelectedItem);
        if (path is null || !SelectedItem.Online || (!File.Exists(path) && !Directory.Exists(path)))
        {
            _ws.Toasts.Show("Drive offline", "Reconnect the drive to show this item in Explorer.", "warn");
            return;
        }
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = false });
        }
        catch (Exception ex) { _ws.Toasts.Show("Explorer error", ex.Message, "error"); }
    }

    private async Task ExportAsync()
    {
        if (Results.Count == 0) { _ws.Toasts.Show("Nothing to export", "Run a search first.", "warn"); return; }
        var target = _ws.SaveFileCallback?.Invoke($"smart-disk-hub-results-{DateTime.Now:yyyyMMdd-HHmm}.csv");
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            var snapshot = Results.ToArray();
            if (target.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var payload = snapshot.Select(x => new
                {
                    x.Name, x.Kind, Bytes = x.Source.Entry.Size, x.Size, x.Drive, x.Availability, x.Location,
                    Modified = x.Source.Entry.ModifiedAt, x.Details
                });
                var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(target, json, _ws.Catalogue.LifetimeToken);
            }
            else
            {
                static string Csv(string? s)
                {
                    if (string.IsNullOrEmpty(s)) return "\"\"";
                    var first = s[0];
                    var safe = first is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + s : s;
                    return "\"" + safe.Replace("\"", "\"\"") + "\"";
                }
                var lines = new List<string>(snapshot.Length + 1) { "Name,Type,SizeBytes,Size,Drive,Status,Location,Modified,Details" };
                foreach (var x in snapshot)
                    lines.Add(string.Join(",", Csv(x.Name), Csv(x.Kind), x.Source.Entry.Size, Csv(x.Size), Csv(x.Drive), Csv(x.Availability), Csv(x.Location), Csv(x.Source.Entry.ModifiedAt.LocalDateTime.ToString("O")), Csv(x.Details)));
                await File.WriteAllLinesAsync(target, lines, _ws.Catalogue.LifetimeToken);
            }
            _ws.Toasts.Show("Exported", Path.GetFileName(target), "ok");
        }
        catch (Exception ex) { _ws.Toasts.Show("Export failed", ex.Message, "error"); }
    }
}
