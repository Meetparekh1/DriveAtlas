using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;

namespace SmartDiskHub.Desktop.ViewModels;

public sealed partial class LockViewModel : PageViewModelBase
{
    private readonly AppWorkspace _ws;
    private string _pin = "";

    public override AppPage Page => AppPage.Lock;
    public override string PageTitle => "Lock";
    public override bool ShowDriveSwitcher => false;

    [ObservableProperty] private int _expectedLength = 4;
    [ObservableProperty] private int _enteredCount;
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private string _footerText = "Enter your PIN to continue";
    [ObservableProperty] private bool _helloAvailable;
    [ObservableProperty] private bool _passwordMode;
    [ObservableProperty] private string _passwordText = "";

    /// <summary>Dynamic dot state (4 dots for a 4-digit PIN, 6 for a 6-digit PIN, etc.).</summary>
    public ObservableCollection<bool> PinDots { get; } = [];

    public event Action? Unlocked;

    public IRelayCommand<string> DigitCommand { get; }
    public IRelayCommand BackspaceCommand { get; }
    public IRelayCommand TogglePasswordModeCommand { get; }
    public IRelayCommand SubmitPasswordCommand { get; }
    public IAsyncRelayCommand WindowsHelloCommand { get; }

    public LockViewModel(AppWorkspace ws)
    {
        _ws = ws;
        DigitCommand = new RelayCommand<string>(OnDigit);
        BackspaceCommand = new RelayCommand(OnBackspace);
        TogglePasswordModeCommand = new RelayCommand(() =>
        {
            PasswordMode = !PasswordMode;
            ErrorText = "";
            PasswordText = "";
        });
        SubmitPasswordCommand = new RelayCommand(TryUnlockPassword);
        WindowsHelloCommand = new AsyncRelayCommand(TryHelloAsync);
        RebuildDots();
    }

    public void RefreshAvailability()
    {
        _pin = "";
        PasswordText = "";
        PasswordMode = false;
        EnteredCount = 0;
        ErrorText = "";

        // Use saved PinLength when present; legacy PINs without stored length default to 4 dots (standard PIN).
        var savedLen = _ws.Settings.PinLength;
        ExpectedLength = savedLen >= 4 ? Math.Min(savedLen, 8) : 4;
        RebuildDots();

        var idle = _ws.Settings.IdleMinutes > 0 ? $"auto-locks after {_ws.Settings.IdleMinutes} min idle" : "manual lock";
        _ = CheckHelloAsync(idle);
    }

    private void RebuildDots()
    {
        PinDots.Clear();
        for (int i = 0; i < ExpectedLength; i++)
            PinDots.Add(i < EnteredCount);
    }

    private async Task CheckHelloAsync(string idle)
    {
        HelloAvailable = await WindowsHelloService.IsAvailableAsync();
        FooterText = HelloAvailable ? $"Windows Hello available · {idle}" : idle;
    }

    private void OnDigit(string? d)
    {
        if (string.IsNullOrEmpty(d) || _pin.Length >= Math.Max(ExpectedLength, 8)) return;
        ErrorText = "";
        _pin += d;
        EnteredCount = _pin.Length;
        if (EnteredCount > ExpectedLength) ExpectedLength = EnteredCount;
        RebuildDots();

        // Check immediately once at least 4 digits are entered so legacy 4/5/6-digit PINs always unlock smoothly.
        if (_pin.Length >= 4 && _ws.Settings.Verify(_pin))
        {
            _pin = "";
            EnteredCount = 0;
            RebuildDots();
            Unlocked?.Invoke();
            return;
        }

        if (_pin.Length >= ExpectedLength)
        {
            // Only show error when we reached the known exact PinLength (or max 8 for legacy).
            ErrorText = "Incorrect PIN. Try again.";
            _pin = "";
            EnteredCount = 0;
            RebuildDots();
        }
    }

    private void OnBackspace()
    {
        if (_pin.Length == 0) return;
        _pin = _pin[..^1];
        EnteredCount = _pin.Length;
        ErrorText = "";
        RebuildDots();
    }

    private void TryUnlockPassword()
    {
        if (string.IsNullOrEmpty(PasswordText)) return;
        if (_ws.Settings.Verify(PasswordText))
        {
            PasswordText = "";
            ErrorText = "";
            Unlocked?.Invoke();
        }
        else
        {
            ErrorText = "Incorrect password. Try again.";
            PasswordText = "";
        }
    }

    private async Task TryHelloAsync()
    {
        var (ok, msg) = await WindowsHelloService.VerifyAsync();
        if (ok) Unlocked?.Invoke();
        else ErrorText = msg;
    }
}
