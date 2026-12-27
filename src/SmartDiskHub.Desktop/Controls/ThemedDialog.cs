using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SmartDiskHub.Desktop.Services;

namespace SmartDiskHub.Desktop.Controls;

/// <summary>
/// Shared themed dialog base window (7.7):
/// - Applies DWM chrome matching the active theme (including HC White/Black) on SourceInitialized
/// - Uses SetResourceReference for live theme updates (DialogSurfaceBrush / TextBrush)
/// - Centred on owner, Esc cancels, Enter triggers default button
/// </summary>
public class ThemedDialog : Window
{
    public ThemedDialog(Window? owner = null, string title = "")
    {
        Title = title;
        Owner = owner;
        WindowStartupLocation = owner is not null
            ? WindowStartupLocation.CenterOwner
            : WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;

        SetResourceReference(BackgroundProperty, "DialogSurfaceBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        SourceInitialized += (_, _) => ThemeService.ApplyCurrentWindowChrome(this);
        PreviewKeyDown += OnDialogPreviewKeyDown;
    }

    private void OnDialogPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (IsModal()) DialogResult = false;
            else Close();
            e.Handled = true;
        }
    }

    private bool IsModal()
    {
        try
        {
            return System.Windows.Interop.ComponentDispatcher.IsThreadModal;
        }
        catch
        {
            return false;
        }
    }

    protected static Button CreatePrimaryButton(string content, bool isDefault = true)
    {
        var btn = new Button
        {
            Content = content,
            IsDefault = isDefault
        };
        btn.SetResourceReference(StyleProperty, "PrimaryButton");
        return btn;
    }

    protected static Button CreateSecondaryButton(string content, bool isCancel = false)
    {
        var btn = new Button
        {
            Content = content,
            IsCancel = isCancel
        };
        btn.SetResourceReference(StyleProperty, "SecondaryButton");
        return btn;
    }

    protected static Button CreateDangerButton(string content)
    {
        var btn = new Button
        {
            Content = content
        };
        btn.SetResourceReference(StyleProperty, "DangerButton");
        return btn;
    }
}
