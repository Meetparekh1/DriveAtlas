using System.Windows;
using System.Windows.Controls;

namespace SmartDiskHub.Desktop.Views;

public partial class DrivesView : UserControl
{
    private enum LayoutBreakpoint { Unknown, Compact, Medium, Wide }

    private LayoutBreakpoint _breakpoint = LayoutBreakpoint.Unknown;

    public DrivesView()
    {
        InitializeComponent();
        Loaded += (_, _) => ApplyBreakpoint(ActualWidth);
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        ApplyBreakpoint(e.NewSize.Width);
    }

    private void ApplyBreakpoint(double width)
    {
        if (width <= 0) return;

        var next = width >= 1040
            ? LayoutBreakpoint.Wide
            : width >= 780
                ? LayoutBreakpoint.Medium
                : LayoutBreakpoint.Compact;

        if (next == _breakpoint) return;
        _breakpoint = next;

        switch (next)
        {
            case LayoutBreakpoint.Wide:
                RightCol.Width = new GridLength(340);
                Grid.SetRow(CatalogueCard, 0);
                Grid.SetColumn(CatalogueCard, 1);
                Grid.SetRowSpan(CatalogueCard, 2);
                CatalogueCard.Margin = new Thickness(0);
                PrimaryDriveCard.Margin = new Thickness(0, 0, 12, 12);
                WeeklyCard.Margin = new Thickness(0, 0, 12, 0);
                LegendGrid.Columns = 5;
                VitalsGrid.Columns = 4;
                SuggestedActionsGrid.Columns = 3;
                KpiPanel.Visibility = Visibility.Visible;
                break;

            case LayoutBreakpoint.Medium:
                RightCol.Width = new GridLength(0);
                Grid.SetRow(CatalogueCard, 2);
                Grid.SetColumn(CatalogueCard, 0);
                Grid.SetRowSpan(CatalogueCard, 1);
                CatalogueCard.Margin = new Thickness(0, 12, 0, 0);
                PrimaryDriveCard.Margin = new Thickness(0, 0, 0, 12);
                WeeklyCard.Margin = new Thickness(0);
                LegendGrid.Columns = 3;
                VitalsGrid.Columns = 2;
                SuggestedActionsGrid.Columns = 2;
                KpiPanel.Visibility = Visibility.Visible;
                break;

            case LayoutBreakpoint.Compact:
                RightCol.Width = new GridLength(0);
                Grid.SetRow(CatalogueCard, 2);
                Grid.SetColumn(CatalogueCard, 0);
                Grid.SetRowSpan(CatalogueCard, 1);
                CatalogueCard.Margin = new Thickness(0, 12, 0, 0);
                PrimaryDriveCard.Margin = new Thickness(0, 0, 0, 12);
                WeeklyCard.Margin = new Thickness(0);
                LegendGrid.Columns = 2;
                VitalsGrid.Columns = 2;
                SuggestedActionsGrid.Columns = 1;
                KpiPanel.Visibility = Visibility.Collapsed;
                break;
        }
    }
}
