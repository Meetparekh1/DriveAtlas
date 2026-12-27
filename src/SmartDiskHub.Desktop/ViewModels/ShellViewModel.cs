using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Converters;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed record NavItemVm(AppPage Page, string Label, string IconKey, string Group, string? Meta = null, string MetaTone = "mute", bool ShowDot = false, string ActiveTag = "")
{
    public string TooltipText => Meta is not null && Meta.StartsWith("Ctrl", StringComparison.Ordinal) ? $"{Label} ({Meta})" : Label;
}

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly AppWorkspace _ws;
    private readonly INavigationService _nav;
    private readonly IDriveScope _scope;
    private readonly Func<AppPage, PageViewModelBase> _pageFactory;
    private readonly Dictionary<AppPage, PageViewModelBase> _pageCache = [];
    private readonly LinkedList<AppPage> _lruOrder = new();

    [ObservableProperty] private PageViewModelBase _currentPageVm;
    [ObservableProperty] private string _breadcrumb = "Overview";
    [ObservableProperty] private bool _sidebarCollapsed;
    [ObservableProperty] private bool _isGlassActive;
    [ObservableProperty] private bool _isGlassDark;
    [ObservableProperty] private string _statusLine = "Checking drives…";
    [ObservableProperty] private string _statusTone = "ok";
    [ObservableProperty] private DriveScopeOption _selectedScope;
    [ObservableProperty] private bool _isPaletteOpen;
    [ObservableProperty] private bool _isNotificationsOpen;
    [ObservableProperty] private bool _isLocked;
    [ObservableProperty] private bool _showDriveSwitcher = true;
    [ObservableProperty] private bool _hasPageLoadError;
    [ObservableProperty] private string _pageLoadErrorDetails = "";

    public ObservableCollection<NavItemVm> HubNav { get; } = [];
    public ObservableCollection<NavItemVm> UtilitiesNav { get; } = [];
    public ObservableCollection<NavItemVm> MaintenanceNav { get; } = [];
    public ObservableCollection<DriveScopeOption> ScopeOptions { get; } = [];
    public ToastService Toasts => _ws.Toasts;
    public OperationProgressService Progress => _ws.Progress;

    public int CachedPageCount => _pageCache.Count;

    public IRelayCommand<AppPage> NavigateCommand { get; }
    public IRelayCommand ToggleSidebarCommand { get; }
    public IRelayCommand OpenPaletteCommand { get; }
    public IRelayCommand OpenSettingsCommand { get; }
    public IRelayCommand LockAppCommand { get; }
    public IRelayCommand ToggleNotificationsCommand { get; }
    public IRelayCommand ClearNotificationsCommand { get; }
    public IRelayCommand CloseNotificationsCommand { get; }
    public IRelayCommand<DriveScopeOption> SelectScopeCommand { get; }
    public IRelayCommand CopyPageLoadErrorCommand { get; }
    public IRelayCommand DismissPageLoadErrorCommand { get; }

    public ShellViewModel(AppWorkspace ws, Func<AppPage, PageViewModelBase> pageFactory)
    {
        _ws = ws;
        _nav = ws.Navigation;
        _scope = ws.DriveScope;
        _pageFactory = pageFactory;

        _currentPageVm = ResolveOrCreatePage(AppPage.Overview);
        _sidebarCollapsed = ws.Settings.SidebarCollapsed;
        _selectedScope = _scope.Current;
        _isGlassActive = ws.Settings.StyleMode == "Glass";
        _isGlassDark = _isGlassActive && !ThemeService.ResolveIsLight(ws.Settings.ThemeMode);

        NavigateCommand = new RelayCommand<AppPage>(p => _nav.Navigate(p));
        ToggleSidebarCommand = new RelayCommand(ToggleSidebar);
        OpenPaletteCommand = new RelayCommand(() => IsPaletteOpen = !IsPaletteOpen);
        OpenSettingsCommand = new RelayCommand(() => _nav.Navigate(AppPage.Settings));
        LockAppCommand = new RelayCommand(() => _ws.Messenger.Send(new LockRequestedMessage()));
        ToggleNotificationsCommand = new RelayCommand(() =>
        {
            IsNotificationsOpen = !IsNotificationsOpen;
            if (IsNotificationsOpen) _ws.Toasts.MarkAllRead();
        });
        ClearNotificationsCommand = new RelayCommand(() => _ws.Toasts.ClearHistory());
        CloseNotificationsCommand = new RelayCommand(() => IsNotificationsOpen = false);
        SelectScopeCommand = new RelayCommand<DriveScopeOption>(opt =>
        {
            if (opt is not null) _scope.Select(opt);
        });
        CopyPageLoadErrorCommand = new RelayCommand(() =>
        {
            try
            {
                if (!string.IsNullOrEmpty(PageLoadErrorDetails))
                    System.Windows.Clipboard.SetText(PageLoadErrorDetails);
                _ws.Toasts.Show("Copied", "Redacted error details copied to clipboard.", "ok");
            }
            catch { }
        });
        DismissPageLoadErrorCommand = new RelayCommand(() =>
        {
            HasPageLoadError = false;
            PageLoadErrorDetails = "";
        });

        RebuildNav();
        RefreshScopeOptions();

        _ws.Messenger.Register<ShellViewModel, NavigationChangedMessage>(this, (r, msg) => r.ApplyNavigation(msg.Page, msg.Parameter));
        _ws.Messenger.Register<ShellViewModel, DriveScopeChangedMessage>(this, (r, _) => r.SelectedScope = r._scope.Current);
        _ws.Messenger.Register<ShellViewModel, DrivesUpdatedMessage>(this, (r, _) =>
        {
            r.RefreshScopeOptions();
            r.RebuildNav();
            r.UpdateStatusLine();
        });
        _ws.Messenger.Register<ShellViewModel, HealthUpdatedMessage>(this, (r, _) => r.RebuildNav());
        _ws.Messenger.Register<ShellViewModel, DuplicatesUpdatedMessage>(this, (r, _) => r.RebuildNav());
        _ws.Messenger.Register<ShellViewModel, TransfersUpdatedMessage>(this, (r, _) => r.RebuildNav());
        _ws.Messenger.Register<ShellViewModel, CleanerTotalsUpdatedMessage>(this, (r, _) => r.RebuildNav());
        _ws.Messenger.Register<ShellViewModel, SettingsChangedMessage>(this, (r, msg) =>
        {
            r.SidebarCollapsed = msg.Settings.SidebarCollapsed;
            r.IsGlassActive = msg.Settings.StyleMode == "Glass";
            r.IsGlassDark = r.IsGlassActive && !ThemeService.ResolveIsLight(msg.Settings.ThemeMode);
            r.TrimPageCache();
        });
        _ws.Messenger.Register<ShellViewModel, OpenCommandPaletteMessage>(this, (r, _) => r.IsPaletteOpen = true);
        _ws.Messenger.Register<ShellViewModel, ToggleSidebarMessage>(this, (r, _) => r.ToggleSidebar());

        _ws.Transfers.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TransferCoordinator.CopyRunning))
                RebuildNav();
        };
        _ws.Progress.OperationsChanged += () => System.Windows.Application.Current?.Dispatcher.InvokeAsync(RebuildNav);

        UpdateStatusLine();
    }

    private PageViewModelBase ResolveOrCreatePage(AppPage page)
    {
        if (!_pageCache.TryGetValue(page, out var vm))
        {
            vm = _pageFactory(page);
            _pageCache[page] = vm;
        }
        _lruOrder.Remove(page);
        _lruOrder.AddFirst(page);
        return vm;
    }

    private void TrimPageCache(AppPage? protectedPage = null)
    {
        var active = protectedPage ?? CurrentPageVm?.Page;
        var maxPages = Math.Max(1, PerformanceProfile.Parse(_ws.Settings.PerformanceMode).PagesKeptAlive);
        while (_lruOrder.Count > maxPages && _lruOrder.Last is { } oldest)
        {
            var victimPage = oldest.Value;
            if (victimPage == active)
            {
                // Move active page out of the tail so it is never evicted while active
                _lruOrder.RemoveLast();
                _lruOrder.AddFirst(victimPage);
                if (_lruOrder.Count <= 1) break;
                continue;
            }
            _lruOrder.RemoveLast();
            if (_pageCache.TryGetValue(victimPage, out var victimVm) && victimVm.CanEvict)
            {
                _pageCache.Remove(victimPage);
                victimVm.OnEvictedFromCache();
            }
        }
    }

    public void ShowPageLoadFailureCard(string redactedDetails)
    {
        PageLoadErrorDetails = redactedDetails;
        HasPageLoadError = true;
        if (_nav.CurrentPage != AppPage.Overview)
            _nav.Navigate(AppPage.Overview);
    }

    private void ApplyNavigation(AppPage page, string? parameter)
    {
        var prevVm = CurrentPageVm;
        if (prevVm is not null && prevVm.Page != page)
            prevVm.OnNavigatedFrom();

        var vm = ResolveOrCreatePage(page);
        CurrentPageVm = vm;
        TrimPageCache(page);
        Breadcrumb = vm.PageTitle;
        ShowDriveSwitcher = vm.ShowDriveSwitcher;
        if (vm.RequiresSingleDrive) _scope.EnsureSingleDriveSelected();
        IsPaletteOpen = false;
        RebuildNav();
        vm.OnNavigatedTo(parameter);
    }

    private void ToggleSidebar()
    {
        var next = !SidebarCollapsed;
        SidebarCollapsed = next;
        _ws.SaveSettings(_ws.Settings with { SidebarCollapsed = next });
    }

    private void RefreshScopeOptions()
    {
        ScopeOptions.Clear();
        foreach (var opt in _scope.Options) ScopeOptions.Add(opt);
        SelectedScope = _scope.Current;
    }

    private void UpdateStatusLine()
    {
        var count = _ws.Catalogue.Rows.Count;
        var hasWarn = _ws.Catalogue.HealthRows.Any(h => h.Reading.State == SmartDiskHub.Domain.DriveHealthState.Warning);
        var hasErr = _ws.Catalogue.Rows.Any(r => r.NeedsAttention);
        StatusTone = hasErr ? "error" : hasWarn ? "warn" : "ok";
        var healthWord = hasErr ? "attention" : hasWarn ? "watch" : "healthy";
        StatusLine = count == 0 ? "No drives found" : $"{count} drive{(count == 1 ? "" : "s")} · {healthWord}";
    }

    private void RebuildNav()
    {
        var cur = _nav.CurrentPage;
        string Tag(AppPage p) => p == cur ? "Active" : "";
        string? ProgressText(AppPage p, string? fallback)
        {
            var op = _ws.Progress.GetForPage(p);
            if (op is { IsActive: true })
                return op.Percent is double pct ? $"{pct:F0}%" : "Working";
            return fallback;
        }
        bool HasActiveOp(AppPage p) => _ws.Progress.GetForPage(p)?.IsActive == true;

        HubNav.Clear();
        HubNav.Add(new(AppPage.Overview, "Overview", "IconHome", "HUB", "Ctrl 1", ActiveTag: Tag(AppPage.Overview)));
        HubNav.Add(new(AppPage.Drives, "Drives & Storage", "IconDrive", "HUB", ProgressText(AppPage.Drives, "Ctrl 2"), ShowDot: HasActiveOp(AppPage.Drives), ActiveTag: Tag(AppPage.Drives)));

        var dupMeta = ProgressText(AppPage.Duplicates, _ws.Duplicates.Groups.Count > 0
            ? SizeFormatter.Format(_ws.Duplicates.TotalWastedBytes)
            : null);
        var cleanerBytes = _ws.LastCleanerReclaimableBytes;
        var cleanerMeta = ProgressText(AppPage.Cleaner, cleanerBytes > 0 ? SizeFormatter.Format(cleanerBytes) : null);
        var healthPct = ComputeLowestHealth();

        UtilitiesNav.Clear();
        UtilitiesNav.Add(new(AppPage.Search, "Deep Search", "IconSearch", "UTILITIES", ProgressText(AppPage.Search, "Ctrl K"), ShowDot: HasActiveOp(AppPage.Search), ActiveTag: Tag(AppPage.Search)));
        UtilitiesNav.Add(new(AppPage.Duplicates, "Duplicates", "IconDuplicates", "UTILITIES", dupMeta, "accent", ShowDot: HasActiveOp(AppPage.Duplicates), ActiveTag: Tag(AppPage.Duplicates)));
        UtilitiesNav.Add(new(AppPage.Analyzer, "Storage Analyzer", "IconAnalyzer", "UTILITIES", ProgressText(AppPage.Analyzer, null), "accent", ShowDot: HasActiveOp(AppPage.Analyzer), ActiveTag: Tag(AppPage.Analyzer)));
        UtilitiesNav.Add(new(AppPage.Transfers, "Transfers", "IconTransfers", "UTILITIES", ProgressText(AppPage.Transfers, null), "accent", ShowDot: HasActiveOp(AppPage.Transfers) || _ws.Transfers.CopyRunning || _ws.Transfers.CopyQueue.Count > 0, ActiveTag: Tag(AppPage.Transfers)));
        UtilitiesNav.Add(new(AppPage.Sync, "Sync & Backup", "IconSync", "UTILITIES", ProgressText(AppPage.Sync, null), "accent", ShowDot: HasActiveOp(AppPage.Sync), ActiveTag: Tag(AppPage.Sync)));

        MaintenanceNav.Clear();
        MaintenanceNav.Add(new(AppPage.Health, "Drive Health", "IconHealth", "MAINTENANCE", ProgressText(AppPage.Health, healthPct is int h ? $"{h}%" : null), "accent", ShowDot: HasActiveOp(AppPage.Health), ActiveTag: Tag(AppPage.Health)));
        MaintenanceNav.Add(new(AppPage.Cleaner, "Cleaner", "IconCleaner", "MAINTENANCE", cleanerMeta, "accent", ShowDot: HasActiveOp(AppPage.Cleaner), ActiveTag: Tag(AppPage.Cleaner)));
    }

    private int? ComputeLowestHealth()
    {
        var scores = _ws.Catalogue.HealthRows
            .Select(r => r.Reading.Nvme is { } n ? Math.Clamp(100 - n.PercentageUsed, 0, 100) : (int?)null)
            .Where(s => s.HasValue)
            .Select(s => s!.Value)
            .ToList();
        return scores.Count > 0 ? scores.Min() : null;
    }
}
