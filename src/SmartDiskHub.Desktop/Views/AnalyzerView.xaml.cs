using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SmartDiskHub.Desktop.Controls;
using SmartDiskHub.Desktop.ViewModels;

namespace SmartDiskHub.Desktop.Views;

public partial class AnalyzerView : UserControl
{
    public AnalyzerView()
    {
        InitializeComponent();
        Treemap.NodeClicked += n => (DataContext as AnalyzerViewModel)?.HandleNodeClick(n);
        Treemap.NodeHovered += n => (DataContext as AnalyzerViewModel)?.HandleNodeHover(n);
        Treemap.NodeActionRequested += (n, a) => (DataContext as AnalyzerViewModel)?.HandleNodeAction(n, a);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Escape or Key.Back)) return;
        if (Keyboard.FocusedElement is TextBox) return;
        if (DataContext is AnalyzerViewModel vm && vm.GoBackOrUp())
            e.Handled = true;
    }

    private void ListRow_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid dg && dg.SelectedItem is TreemapNode node && DataContext is AnalyzerViewModel vm)
            vm.HandleNodeClick(node);
    }
}
