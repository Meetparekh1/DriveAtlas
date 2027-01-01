using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.Services;

public sealed partial class ToastItem : ObservableObject
{
    public Guid Id { get; }
    public string Title { get; }
    public string Detail { get; }
    public string Tone { get; }
    public DateTimeOffset CreatedAt { get; }
    public string Category { get; }
    public AppPage? TargetPage { get; }

    [ObservableProperty] private bool _isRead;

    public ToastItem(Guid id, string title, string detail, string tone, DateTimeOffset createdAt = default,
        string? category = null, AppPage? targetPage = null, bool isRead = false)
    {
        Id = id;
        Title = title;
        Detail = detail;
        Tone = string.IsNullOrWhiteSpace(tone) ? "info" : tone;
        CreatedAt = createdAt == default ? DateTimeOffset.UtcNow : createdAt;
        var (inferredCategory, inferredPage) = InferMetadata(title, detail);
        Category = string.IsNullOrWhiteSpace(category) ? inferredCategory : category;
        TargetPage = targetPage ?? inferredPage;
        _isRead = isRead;
    }

    public string TimeText => CreatedAt.ToLocalTime().ToString("HH:mm");

    public string FullTimeText => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    public string RelativeTimeText
    {
        get
        {
            var span = DateTimeOffset.UtcNow - CreatedAt;
            if (span.TotalSeconds < 45) return "just now";
            if (span.TotalMinutes < 60) return $"{Math.Max(1, (int)span.TotalMinutes)}m ago";
            if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
            return $"{(int)span.TotalDays}d ago";
        }
    }

    public string DisplayTimeText => $"{RelativeTimeText} · {TimeText}";

    public bool HasTargetPage => TargetPage.HasValue;

    public string TargetPageLabel => TargetPage switch
    {
        AppPage.Overview => "Open Overview",
        AppPage.Drives => "Open Drives",
        AppPage.Search => "Open Search",
        AppPage.Duplicates => "Open Duplicates",
        AppPage.Compare => "Open Compare",
        AppPage.Analyzer => "Open Analyzer",
        AppPage.Transfers => "Open Transfers",
        AppPage.Sync => "Open Sync",
        AppPage.Health => "Open Health",
        AppPage.Cleaner => "Open Cleaner",
        AppPage.Settings => "Open Settings",
        _ => "Open"
    };

    public string ToneIconKey => Tone.ToLowerInvariant() switch
    {
        "error" or "danger" => "IconClose",
        "warn" or "warning" => "IconBell",
        "ok" or "success" => "IconCheck",
        _ => "IconBell"
    };

    public bool IsWarningOrError =>
        Tone.Equals("warn", StringComparison.OrdinalIgnoreCase) ||
        Tone.Equals("warning", StringComparison.OrdinalIgnoreCase) ||
        Tone.Equals("error", StringComparison.OrdinalIgnoreCase) ||
        Tone.Equals("danger", StringComparison.OrdinalIgnoreCase);

    public bool IsError =>
        Tone.Equals("error", StringComparison.OrdinalIgnoreCase) ||
        Tone.Equals("danger", StringComparison.OrdinalIgnoreCase);

    public void RefreshRelativeTime() => OnPropertyChanged(nameof(RelativeTimeText));

    private static (string Category, AppPage? Page) InferMetadata(string title, string detail)
    {
        var text = $"{title} {detail}".ToLowerInvariant();
        if (text.Contains("health") || text.Contains("smart") || text.Contains("temp"))
            return ("Health", AppPage.Health);
        if (text.Contains("duplicate") || text.Contains("dup"))
            return ("Duplicates", AppPage.Duplicates);
        if (text.Contains("clean") || text.Contains("recycle") || text.Contains("reclaim"))
            return ("Cleaner", AppPage.Cleaner);
        if (text.Contains("transfer") || text.Contains("copy") || text.Contains("move"))
            return ("Transfer", AppPage.Transfers);
        if (text.Contains("sync") || text.Contains("backup"))
            return ("Sync", AppPage.Sync);
        if (text.Contains("compare"))
            return ("Compare", AppPage.Compare);
        if (text.Contains("analyz") || text.Contains("storage"))
            return ("Analyzer", AppPage.Analyzer);
        if (text.Contains("search") || text.Contains("index"))
            return ("Search", AppPage.Search);
        if (text.Contains("drive") || text.Contains("disk") || text.Contains("usb") || text.Contains("mount"))
            return ("Drive", AppPage.Drives);
        return ("System", null);
    }
}

public sealed partial class ToastService : ObservableObject
{
    public ObservableCollection<ToastItem> Items { get; } = [];
    public ObservableCollection<ToastItem> History { get; } = [];
    public ObservableCollection<ToastItem> FilteredHistory { get; } = [];

    [ObservableProperty] private int _unreadCount;
    [ObservableProperty] private string _activeFilter = "All";

    public bool HasUnread => UnreadCount > 0;
    public int TotalCount => History.Count;
    public int FilteredCount => FilteredHistory.Count;
    public string BadgeText => UnreadCount > 9 ? "9+" : UnreadCount.ToString();

    public string HighestUnreadTone
    {
        get
        {
            if (History.Any(i => !i.IsRead && i.IsError)) return "error";
            if (History.Any(i => !i.IsRead && i.IsWarningOrError)) return "warn";
            if (UnreadCount > 0) return "info";
            return "none";
        }
    }

    public string SummaryText => UnreadCount > 0
        ? $"{TotalCount} total · {UnreadCount} unread"
        : TotalCount == 0
            ? "No notifications yet"
            : $"{TotalCount} total · all read";

    partial void OnUnreadCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(BadgeText));
        OnPropertyChanged(nameof(HighestUnreadTone));
        OnPropertyChanged(nameof(SummaryText));
    }

    partial void OnActiveFilterChanged(string value) => RebuildFilteredHistory();

    public ToastService(IMessenger messenger)
    {
        messenger.Register<ToastService, ToastMessage>(this, (r, msg) => r.Show(msg.Title, msg.Detail, msg.Tone));
    }

    public void MarkAllRead()
    {
        foreach (var item in History)
            item.IsRead = true;
        UnreadCount = 0;
        RebuildFilteredHistory();
        NotifyCountsChanged();
    }

    public void DismissItem(ToastItem? item)
    {
        if (item is null) return;
        Items.Remove(item);
        if (History.Remove(item))
        {
            if (!item.IsRead && UnreadCount > 0)
                UnreadCount = Math.Max(0, UnreadCount - 1);
            RebuildFilteredHistory();
            NotifyCountsChanged();
        }
    }

    public void ClearHistory()
    {
        History.Clear();
        FilteredHistory.Clear();
        UnreadCount = 0;
        NotifyCountsChanged();
    }

    public void RefreshTimestamps()
    {
        foreach (var item in History)
            item.RefreshRelativeTime();
    }

    public void SetFilter(string filter)
    {
        ActiveFilter = string.IsNullOrWhiteSpace(filter) ? "All" : filter;
    }

    public void Show(string title, string detail, string tone = "info", string? category = null, AppPage? targetPage = null)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        dispatcher.InvokeAsync(async () =>
        {
            var item = new ToastItem(Guid.NewGuid(), title, detail, tone, DateTimeOffset.UtcNow, category, targetPage, isRead: false);
            Items.Insert(0, item);
            History.Insert(0, item);
            UnreadCount++;
            while (Items.Count > 3) Items.RemoveAt(Items.Count - 1);
            while (History.Count > 50)
            {
                var removed = History[^1];
                History.RemoveAt(History.Count - 1);
                if (!removed.IsRead && UnreadCount > 0)
                    UnreadCount = Math.Max(0, UnreadCount - 1);
            }
            RebuildFilteredHistory();
            NotifyCountsChanged();

            await Task.Delay(4500);
            Items.Remove(item);
        }, DispatcherPriority.Normal);
    }

    private void RebuildFilteredHistory()
    {
        FilteredHistory.Clear();
        IEnumerable<ToastItem> source = ActiveFilter switch
        {
            "Unread" => History.Where(i => !i.IsRead),
            "Alerts" => History.Where(i => i.IsWarningOrError),
            "Info" => History.Where(i => !i.IsWarningOrError),
            _ => History
        };
        foreach (var item in source)
            FilteredHistory.Add(item);
        OnPropertyChanged(nameof(FilteredCount));
    }

    private void NotifyCountsChanged()
    {
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(FilteredCount));
        OnPropertyChanged(nameof(HighestUnreadTone));
        OnPropertyChanged(nameof(SummaryText));
    }
}
