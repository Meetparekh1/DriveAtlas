using System.Windows;
using System.Windows.Controls;
using SmartDiskHub.Desktop.ViewModels;

namespace SmartDiskHub.Desktop.Views;

public partial class TransfersView : UserControl
{
    public TransfersView() => InitializeComponent();

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (DataContext is TransfersViewModel vm && e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            vm.Transfers.AddCopySources(paths);
            vm.Transfers.CopySourcePath = paths[0];
        }
    }
}
