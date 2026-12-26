using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed partial class TransfersViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;

    public override AppPage Page => AppPage.Transfers;
    public override string PageTitle => "Transfers";

    public TransferCoordinator Transfers => _ws.Transfers;

    [ObservableProperty] private string _selectedTab = "Queue";
    [ObservableProperty] private bool _oneAtATime = true;
    [ObservableProperty] private bool _speedLimitEnabled;
    [ObservableProperty] private bool _shutdownWhenDone;

    public IRelayCommand<string> SetTabCommand { get; }
    public IRelayCommand AddFilesCommand { get; }
    public IRelayCommand AddFolderCommand { get; }
    public IRelayCommand PickDestinationCommand { get; }

    public TransfersViewModel(AppWorkspace ws)
    {
        _ws = ws;
        SetTabCommand = new RelayCommand<string>(t => { if (!string.IsNullOrWhiteSpace(t)) SelectedTab = t; });
        AddFilesCommand = new RelayCommand(() =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Add files to transfer queue", Multiselect = true, CheckFileExists = true };
            if (dlg.ShowDialog() == true)
            {
                _ws.Transfers.AddCopySources(dlg.FileNames);
                if (dlg.FileNames.Length > 0) _ws.Transfers.CopySourcePath = dlg.FileNames[0];
            }
        });
        AddFolderCommand = new RelayCommand(() =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Add folder to transfer queue", Multiselect = true };
            if (dlg.ShowDialog() == true)
            {
                _ws.Transfers.AddCopySources(dlg.FolderNames);
                if (dlg.FolderNames.Length > 0) _ws.Transfers.CopySourcePath = dlg.FolderNames[0];
            }
        });
        PickDestinationCommand = new RelayCommand(() =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose transfer destination folder" };
            if (dlg.ShowDialog() == true) _ws.Transfers.CopyDestinationFolder = dlg.FolderName;
        });

        TopBarActions.Add(new("+ New transfer", "IconPlus", AddFilesCommand, IsPrimary: true));
    }
}
