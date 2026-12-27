using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using SmartDiskHub.Desktop.Services;

namespace SmartDiskHub.Desktop.Controls;

public partial class BrandMark : UserControl
{
    private static readonly BitmapImage DarkIcon = CreateFrozen("pack://application:,,,/SmartDiskHub;component/Assets/SmartDiskHub.png");
    private static readonly BitmapImage LightIcon = CreateFrozen("pack://application:,,,/SmartDiskHub;component/Assets/SmartDiskHub-light.png");

    public BrandMark()
    {
        InitializeComponent();
        UpdateIcon();
        ThemeService.SubscribeWeak(this, static el => ((BrandMark)el).UpdateIcon());
    }

    private void UpdateIcon()
    {
        IconImage.Source = ThemeService.CurrentIsLight ? LightIcon : DarkIcon;
    }

    private static BitmapImage CreateFrozen(string packUri)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri(packUri, UriKind.Absolute);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
