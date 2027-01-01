using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Infrastructure;

namespace SmartDiskHub.Desktop;

public sealed record LocalAppSettings(
    bool LightTheme = true,
    string? Salt = null,
    string? PasswordHash = null,
    string[]? ExcludedFolders = null,
    int IdleMinutes = 0,
    DriveProfile Profile = DriveProfile.Balanced,
    int ScanLimit = 0,
    int PauseTemperature = 60,
    bool PrepareSamples = false,
    bool SkipSleeping = true)
{
    private const int Iterations = 600_000;
    public bool StartWithWindows { get; init; }
    public bool TrayHealthAlerts { get; init; }
    public string BackgroundMode { get; init; } = "Normal";
    public string? BackgroundImage { get; init; } = BackgroundImageService.DefaultWallpaperKey;
    public string AccentTheme { get; init; } = "Lime";
    public bool SidebarCollapsed { get; init; }

    // v2 design settings (Glass Light with bundled default wallpaper)
    public string StyleMode { get; init; } = "Glass"; // "Flat" or "Glass" (default)
    public string ThemeMode { get; init; } = "Light"; // "Light" (default), "Dark", "System"
    public string PerformanceMode { get; init; } = "Balanced"; // "Low", "Balanced", "High"
    public string AnimationsMode { get; init; } = "Reduced"; // "Full", "Reduced" (default), "Off"
    public bool CompactMode { get; init; }
    public bool AnimationsEnabled { get; init; } = true;
    public int PinLength { get; init; } // 0 = legacy unknown (defaults to 4 dots on Lock screen)

    // v4.4 Part 3 Appearance & Accessibility settings
    public string BackgroundType { get; init; } = "Image"; // "Default", "Solid", "Image" (default)
    public string BackgroundSolidHex { get; init; } = "#5B8CF0";
    public string BackgroundImageFit { get; init; } = "Fill"; // "Fill", "Fit", "Centre", "Tile"
    public string BackgroundImagePosition { get; init; } = "Top"; // "Centre", "Top", "Bottom", "Left", "Right"
    public int BackgroundDimPercent { get; init; } = 35; // 0..80
    public int GlassBlurRadius { get; init; } = 40; // 0..40 (0 in Flat, 40 default in Glass)
    public int CardOpacityPercent { get; init; } = 40; // 40..90
    public string ReduceTransparencyMode { get; init; } = "FollowWindows"; // "FollowWindows", "On", "Off"

    // v4.4 Part 6 Beta settings
    public bool HasCompletedFirstRun { get; init; }
    public bool CheckForUpdates { get; init; } = true;

    // Phase 3 Cleaner hardening settings
    public int CleanerMinimumAgeHours { get; init; } = 24;

    // Phase 4 Scaled VACUUM threshold settings
    public int VacuumMinFreelistMb { get; init; } = 50;
    public int VacuumMinFreelistPercent { get; init; } = 25;
    public bool AllowLargeCatalogueDb { get; init; }

    // Phase 6 Window / Tray close behavior ("Tray" default or "Exit")
    public string CloseWindowAction { get; init; } = "Tray";

    // Phase 8 Hashing I/O cap (only applied to full content hashing when HashingIoCap flag is enabled)
    public bool LimitHashingReadSpeed { get; init; }
    public int HashingMaxReadMiBpsSsd { get; init; } = 150;
    public int HashingMaxReadMiBpsHdd { get; init; } = 50;

    public bool LockEnabled => PasswordHash is not null;

    public static string FileForCatalogue(string databasePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "settings.json");

    public static LocalAppSettings Load(string path)
    {
        if (!File.Exists(path) && !File.Exists(path + ".bak")) return new();
        LocalAppSettings settings;
        try { settings = Read(path); }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException)
        {
            if (File.Exists(path + ".bak"))
            {
                try
                {
                    settings = Read(path + ".bak");
                    WriteSettings(path, settings, keepPrevious: false);
                }
                catch (Exception backupError) when (backupError is IOException or JsonException or InvalidDataException)
                {
                    System.Diagnostics.Trace.TraceWarning("Settings backup unreadable, resetting to defaults: {0}", backupError.Message);
                    return new();
                }
            }
            else
            {
                System.Diagnostics.Trace.TraceWarning("Settings unreadable and no backup found, resetting to defaults: {0}", error.Message);
                return new();
            }
        }
        return settings with
        {
            ScanLimit = Math.Clamp(settings.ScanLimit, 0, 4096),
            CleanerMinimumAgeHours = Math.Clamp(settings.CleanerMinimumAgeHours, 0, 720),
            VacuumMinFreelistMb = Math.Clamp(settings.VacuumMinFreelistMb, 1, 10_240),
            VacuumMinFreelistPercent = Math.Clamp(settings.VacuumMinFreelistPercent, 1, 100),
            HashingMaxReadMiBpsSsd = Math.Clamp(settings.HashingMaxReadMiBpsSsd, 1, 10_000),
            HashingMaxReadMiBpsHdd = Math.Clamp(settings.HashingMaxReadMiBpsHdd, 1, 10_000),
            PauseTemperature = settings.PauseTemperature is >= 35 and <= 85 ? settings.PauseTemperature : 60,
            Profile = Enum.IsDefined(settings.Profile) ? settings.Profile : DriveProfile.Balanced,
            BackgroundMode = settings.BackgroundMode is "Normal" or "Blur" or "Custom" ? settings.BackgroundMode : "Normal",
            StyleMode = settings.StyleMode is "Flat" or "Glass" ? settings.StyleMode : "Flat",
            ThemeMode = settings.ThemeMode is "Light" or "Dark" or "System" ? settings.ThemeMode : (settings.LightTheme ? "Light" : "Dark"),
            CloseWindowAction = settings.CloseWindowAction is "Tray" or "Exit" ? settings.CloseWindowAction : "Tray",
            PerformanceMode = settings.PerformanceMode is "Low" or "Balanced" or "High" ? settings.PerformanceMode : "Balanced",
            AnimationsMode = settings.AnimationsMode is "Full" or "Reduced" or "Off" ? settings.AnimationsMode : "Full",
            AccentTheme = ThemeService.FindAccent(settings.AccentTheme).Name
        };
    }

    private static LocalAppSettings Read(string path)
    {
        var settings = JsonSerializer.Deserialize<LocalAppSettings>(File.ReadAllText(path)) ??
            throw new InvalidDataException("The application settings are empty.");
        try
        {
            if ((settings.Salt is null) != (settings.PasswordHash is null) ||
                (settings.LockEnabled && (Convert.FromBase64String(settings.Salt!).Length != 16 ||
                    Convert.FromBase64String(settings.PasswordHash!).Length != 32)))
                throw new InvalidDataException("The app lock settings are invalid.");
        }
        catch (FormatException error) { throw new InvalidDataException("The app lock settings are invalid.", error); }
        return settings;
    }

    public LocalAppSettings SetPassword(string password)
    {
        if (password.Length < 4 || (password.Length < 8 && !password.All(char.IsAsciiDigit)))
            throw new ArgumentException("Use at least four PIN digits or eight password characters.", nameof(password));
        var salt = RandomNumberGenerator.GetBytes(16);
        var pinLen = password.All(char.IsAsciiDigit) ? password.Length : 0;
        return this with { Salt = Convert.ToBase64String(salt), PasswordHash = Convert.ToBase64String(Derive(password, salt)), PinLength = pinLen };
    }

    public bool Verify(string password) => LockEnabled && CryptographicOperations.FixedTimeEquals(
        Convert.FromBase64String(PasswordHash!), Derive(password, Convert.FromBase64String(Salt!)));

    public void Save(string path) => WriteSettings(path, this, keepPrevious: true);

    private static void WriteSettings(string path, LocalAppSettings settings, bool keepPrevious)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings));
            if (keepPrevious && File.Exists(path)) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static byte[] Derive(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
}
