using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.ViewModels;

public abstract partial class PageViewModelBase : ObservableObject
{
    public abstract AppPage Page { get; }
    public abstract string PageTitle { get; }
    public virtual bool ShowDriveSwitcher => true;
    public virtual bool RequiresSingleDrive => false;
    public virtual bool CanEvict => true;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _errorMessage;

    public ObservableCollection<PageActionItem> TopBarActions { get; } = [];

    public virtual void OnNavigatedTo(string? parameter = null) { }

    public virtual void OnNavigatedFrom() { }

    public virtual void OnEvictedFromCache() => OnNavigatedFrom();
}

public sealed record PageActionItem(string Label, string IconKey, System.Windows.Input.ICommand Command, bool IsPrimary = false);
