using Microsoft.Win32;

namespace SmartDiskHub.Desktop;

internal static class StartupRegistration
{
    private const string RunKey=@"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName="SmartDiskHub";

    public static void Apply(bool enabled)
    {
        using var key=Registry.CurrentUser.OpenSubKey(RunKey,writable:true)
            ??throw new InvalidOperationException("Windows startup settings are unavailable.");
        if(enabled)
        {
            var executable=Environment.ProcessPath??throw new InvalidOperationException("The app path is unavailable.");
            key.SetValue(ValueName,$"\"{executable}\" --startup",RegistryValueKind.String);
        }
        else key.DeleteValue(ValueName,throwOnMissingValue:false);
    }
}
