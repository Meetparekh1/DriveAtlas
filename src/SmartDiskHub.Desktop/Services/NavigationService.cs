using CommunityToolkit.Mvvm.Messaging;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.Services;

public interface INavigationService
{
    AppPage CurrentPage { get; }
    AppPage PreviousPage { get; }
    void Navigate(AppPage page, string? parameter = null);
    void GoBack();
}

public sealed class NavigationService(IMessenger messenger) : INavigationService
{
    public AppPage CurrentPage { get; private set; } = AppPage.Overview;
    public AppPage PreviousPage { get; private set; } = AppPage.Overview;

    public void Navigate(AppPage page, string? parameter = null)
    {
        if (page == CurrentPage && parameter is null) return;
        if (CurrentPage is not (AppPage.Settings or AppPage.Lock or AppPage.ThemeLab))
            PreviousPage = CurrentPage;
        CurrentPage = page;
        messenger.Send(new NavigationChangedMessage(page, parameter));
    }

    public void GoBack() => Navigate(PreviousPage);
}
