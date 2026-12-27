using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.Services;

public sealed record ToastItem(Guid Id, string Title, string Detail, string Tone, DateTimeOffset CreatedAt = default)
{
    public string TimeText => CreatedAt == default ? "now" : CreatedAt.ToLocalTime().ToString("HH:mm");
}

public sealed partial class ToastService : ObservableObject
{
    public ObservableCollection<ToastItem> Items { get; } = [];
    public ObservableCollection<ToastItem> History { get; } = [];

    [ObservableProperty] private int _unreadCount;
    public bool HasUnread => UnreadCount > 0;

    partial void OnUnreadCountChanged(int value) => OnPropertyChanged(nameof(HasUnread));

    public ToastService(IMessenger messenger)
    {
        messenger.Register<ToastService, ToastMessage>(this, (r, msg) => r.Show(msg.Title, msg.Detail, msg.Tone));
    }

    public void MarkAllRead() => UnreadCount = 0;

    public void ClearHistory()
    {
        History.Clear();
        UnreadCount = 0;
    }

    public void Show(string title, string detail, string tone = "info")
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        dispatcher.InvokeAsync(async () =>
        {
            var item = new ToastItem(Guid.NewGuid(), title, detail, tone, DateTimeOffset.UtcNow);
            Items.Insert(0, item);
            History.Insert(0, item);
            UnreadCount++;
            while (Items.Count > 3) Items.RemoveAt(Items.Count - 1);
            while (History.Count > 50) History.RemoveAt(History.Count - 1);

            await Task.Delay(4500);
            Items.Remove(item);
        }, DispatcherPriority.Normal);
    }
}
