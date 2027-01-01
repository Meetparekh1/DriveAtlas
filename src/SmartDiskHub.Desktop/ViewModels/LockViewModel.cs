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
    private int _failedAttempts;
    private DateTimeOffset _lockoutUntilUtc = DateTimeOffset.MinValue;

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
        // For legacy PINs (PinLength == 0), require explicit Enter/Submit instead of
        // auto-verifying each digit (avoids a length oracle and redundant PBKDF2 work).
        if (hasKnownLength && _pin.Length >= ExpectedLength)
        {
            await VerifyPinAsync(_pin, persistLength: false);
        }
    }

    private bool IsLockedOut(out string message)
    {
        var remaining = _lockoutUntilUtc - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            var secs = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
            message = $"Too many failed attempts. Try again in {secs}s.";
            return true;
        }
        message = "";
        return false;
    }

    private void RecordFailedAttempt()
    {
        _failedAttempts++;
        if (_failedAttempts >= 5)
        {
            var shift = Math.Min(_failedAttempts - 5, 4);
            var seconds = Math.Min(60, 5 * (1 << shift)); // 5s, 10s, 20s, 40s, 60s
            _lockoutUntilUtc = DateTimeOffset.UtcNow.AddSeconds(seconds);
        }
    }

    private void ResetLockout()
    {
        _failedAttempts = 0;
        _lockoutUntilUtc = DateTimeOffset.MinValue;
    }

    private async Task TrySubmitLegacyPinAsync()
    {
        if (_isVerifying || _pin.Length == 0) return;
        await VerifyPinAsync(_pin, persistLength: _ws.Settings.PinLength < 4, showErrorIfWrong: true);
    }

    private async Task VerifyPinAsync(string candidate, bool persistLength, bool showErrorIfWrong = true)
    {
        if (_isVerifying) return;
        if (IsLockedOut(out var lockMsg))
        {
            ErrorText = lockMsg;
            _pin = "";
            EnteredCount = 0;
            RebuildDots();
            return;
        }
        _isVerifying = true;
        IsVerifyingState = true;
        try
        {
            var settings = _ws.Settings;
            var ok = await Task.Run(() => settings.Verify(candidate));
            if (ok)
            {
                ResetLockout();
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
                RecordFailedAttempt();
                ErrorText = IsLockedOut(out var afterMsg) ? afterMsg : "Incorrect PIN. Try again.";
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
        if (IsLockedOut(out var lockMsg))
        {
            ErrorText = lockMsg;
            PasswordText = "";
            return;
        }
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
                ResetLockout();
                PasswordText = "";
                ErrorText = "";
                Unlocked?.Invoke();
            }
            else
            {
                RecordFailedAttempt();
                ErrorText = IsLockedOut(out var afterMsg) ? afterMsg : "Incorrect password. Try again.";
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
