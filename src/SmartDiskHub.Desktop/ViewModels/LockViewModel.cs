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
    private bool _isVerifying;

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
    [ObservableProperty] private bool _isVerifyingState;

    /// <summary>Dynamic dot state (4 dots for a 4-digit PIN, 6 for a 6-digit PIN, etc.).</summary>
    public ObservableCollection<bool> PinDots { get; } = [];

    public event Action? Unlocked;

    public IAsyncRelayCommand<string> DigitCommand { get; }
    public IRelayCommand BackspaceCommand { get; }
    public IRelayCommand TogglePasswordModeCommand { get; }
    public IAsyncRelayCommand SubmitPasswordCommand { get; }
    public IAsyncRelayCommand SubmitPinCommand { get; }
    public IAsyncRelayCommand WindowsHelloCommand { get; }

    public LockViewModel(AppWorkspace ws)
    {
        _ws = ws;
        DigitCommand = new AsyncRelayCommand<string>(OnDigitAsync);
        BackspaceCommand = new RelayCommand(OnBackspace);
        TogglePasswordModeCommand = new RelayCommand(() =>
        {
            if (_isVerifying) return;
            PasswordMode = !PasswordMode;
            ErrorText = "";
            PasswordText = "";
        });
        SubmitPasswordCommand = new AsyncRelayCommand(TryUnlockPasswordAsync);
        SubmitPinCommand = new AsyncRelayCommand(TrySubmitLegacyPinAsync);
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

    private async Task OnDigitAsync(string? d)
    {
        if (_isVerifying || string.IsNullOrEmpty(d) || _pin.Length >= Math.Max(ExpectedLength, 8)) return;
        ErrorText = "";
        _pin += d;
        EnteredCount = _pin.Length;
        if (EnteredCount > ExpectedLength) ExpectedLength = EnteredCount;
        RebuildDots();

        var savedLen = _ws.Settings.PinLength;
        var hasKnownLength = savedLen >= 4;

        // When exact PinLength is known, auto-verify only at ExpectedLength.
        // For legacy PINs (PinLength == 0), allow up to 8 digits with explicit Enter/Submit
        // and persist detected PinLength on successful unlock.
        if (hasKnownLength && _pin.Length >= ExpectedLength)
        {
            await VerifyPinAsync(_pin, persistLength: false);
        }
        else if (!hasKnownLength && _pin.Length >= 4)
        {
            await VerifyPinAsync(_pin, persistLength: true, showErrorIfWrong: _pin.Length >= 8);
        }
    }

    private async Task TrySubmitLegacyPinAsync()
    {
        if (_isVerifying || _pin.Length == 0) return;
        await VerifyPinAsync(_pin, persistLength: _ws.Settings.PinLength < 4, showErrorIfWrong: true);
    }

    private async Task VerifyPinAsync(string candidate, bool persistLength, bool showErrorIfWrong = true)
    {
        if (_isVerifying) return;
        _isVerifying = true;
        IsVerifyingState = true;
        try
        {
            var settings = _ws.Settings;
            var ok = await Task.Run(() => settings.Verify(candidate));
            if (ok)
            {
                if (persistLength && settings.PinLength < 4)
                {
                    _ws.SettingsStore.Update(settings with { PinLength = candidate.Length });
                }
                _pin = "";
                EnteredCount = 0;
                ErrorText = "";
                RebuildDots();
                Unlocked?.Invoke();
                return;
            }

            if (showErrorIfWrong)
            {
                ErrorText = "Incorrect PIN. Try again.";
                _pin = "";
                EnteredCount = 0;
                RebuildDots();
            }
        }
        finally
        {
            _isVerifying = false;
            IsVerifyingState = false;
        }
    }

    private void OnBackspace()
    {
        if (_isVerifying || _pin.Length == 0) return;
        _pin = _pin[..^1];
        EnteredCount = _pin.Length;
        ErrorText = "";
        RebuildDots();
    }

    private async Task TryUnlockPasswordAsync()
    {
        if (_isVerifying || string.IsNullOrEmpty(PasswordText)) return;
        var candidate = PasswordText;
        _isVerifying = true;
        IsVerifyingState = true;
        ErrorText = "";
        try
        {
            var settings = _ws.Settings;
            var ok = await Task.Run(() => settings.Verify(candidate));
            if (ok)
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
        finally
        {
            _isVerifying = false;
            IsVerifyingState = false;
        }
    }

    private async Task TryHelloAsync()
    {
        var (ok, msg) = await WindowsHelloService.VerifyAsync();
        if (ok) Unlocked?.Invoke();
        else ErrorText = msg;
    }
}
