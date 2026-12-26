using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.Services;

public sealed record ToastItem(Guid Id, string Title, string Detail, string Tone);

public sealed class ToastService
{
    public ObservableCollection<ToastItem> Items { get; } = [];
    public ObservableCollection<ToastItem> History { get; } = [];

    public ToastService(IMessenger messenger)
    {
        messenger.Register<ToastService, ToastMessage>(this, (r, msg) => r.Show(msg.Title, msg.Detail, msg.Tone));
    }

    public void Show(string title, string detail, string tone = "info")
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        dispatcher.InvokeAsync(async () =>
        {
            var item = new ToastItem(Guid.NewGuid(), title, detail, tone);
            Items.Insert(0, item);
            History.Insert(0, item);
            while (Items.Count > 3) Items.RemoveAt(Items.Count - 1);
            while (History.Count > 30) History.RemoveAt(History.Count - 1);

            await Task.Delay(4500);
            Items.Remove(item);
        }, DispatcherPriority.Normal);
    }
}
