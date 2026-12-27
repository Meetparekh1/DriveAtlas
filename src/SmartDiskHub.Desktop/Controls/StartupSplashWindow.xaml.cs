using System.Windows;

namespace SmartDiskHub.Desktop.Controls;

public partial class StartupSplashWindow : Window
{
    public StartupSplashWindow()
    {
        InitializeComponent();
    }

    public void SetStatus(string status) => StatusText.Text = status;
}
