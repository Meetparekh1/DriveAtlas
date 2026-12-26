using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SmartDiskHub.Desktop.ViewModels;

namespace SmartDiskHub.Desktop.Views;

public partial class LockView : UserControl
{
    public LockView()
    {
        InitializeComponent();
        Loaded += (_, _) => Focus();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Dispatcher.BeginInvoke(() => Focus(), System.Windows.Threading.DispatcherPriority.Input);
        };
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not LockViewModel vm || vm.PasswordMode) return;

        string? digit = e.Key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(e.Key - Key.D0)).ToString(),
            >= Key.NumPad0 and <= Key.NumPad9 => ((int)(e.Key - Key.NumPad0)).ToString(),
            _ => null
        };
        if (digit is not null)
        {
            vm.DigitCommand.Execute(digit);
            e.Handled = true;
        }
        else if (e.Key == Key.Back)
        {
            vm.BackspaceCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void PwdBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            UnlockPwd_Click(sender, e);
            e.Handled = true;
        }
    }

    private void UnlockPwd_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not LockViewModel vm) return;
        vm.PasswordText = PwdBox.Password;
        vm.SubmitPasswordCommand.Execute(null);
        PwdBox.Clear();
    }
}
