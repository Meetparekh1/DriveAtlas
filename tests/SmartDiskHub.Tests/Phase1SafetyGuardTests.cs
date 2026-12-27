using SmartDiskHub.Domain;
using SmartDiskHub.Domain.Safety;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Phase1SafetyGuardTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeProfile;
    private readonly PathSafetyGuard _realGuard;

    public Phase1SafetyGuardTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sdh-phase1-{Guid.NewGuid():N}");
        _fakeProfile = Path.Combine(Path.GetPathRoot(_tempDir) ?? @"C:\", "sdh-fake-profile", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var configPath = Path.Combine(AppContext.BaseDirectory, "config", "safety-rules.json");
        Assert.True(File.Exists(configPath), $"Real safety-rules.json must be copied to output: {configPath}");

        _realGuard = PathSafetyGuard.LoadFromFile(
            configPath,
            userProfileOverride: _fakeProfile,
            extraAllowedUserRoots:
            [
                Path.Combine(_fakeProfile, "AppData", "Local", "Temp"),
                Path.Combine(_fakeProfile, "AppData", "Local", "Microsoft", "Edge", "User Data", "Default", "Cache")
            ]);
        Assert.False(_realGuard.IsFailClosed);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { /* best effort cleanup */ }
    }

    [Fact]
    public void MissingConfig_FailsClosed_BlocksAllScopes()
    {
        string? warning = null;
        var guard = PathSafetyGuard.LoadFromFile(
            Path.Combine(_tempDir, "missing-safety-rules.json"),
            logWarning: w => warning = w);

        Assert.True(guard.IsFailClosed);
        Assert.NotNull(warning);

        var safeTempFile = Path.Combine(_tempDir, "harmless.tmp");
        foreach (var scope in Enum.GetValues<DeletionScope>())
        {
            var decision = guard.Check(safeTempFile, scope, new SafetyCheckContext { UserConfirmedItem = true, UserAddedRoots = [_tempDir] });
            Assert.False(decision.IsAllowed);
            Assert.Equal(SafetyReasonCode.ConfigUnavailable, decision.ReasonCode);
        }
    }

    [Fact]
    public void CorruptConfig_FailsClosed()
    {
        var corruptPath = Path.Combine(_tempDir, "corrupt.json");
        File.WriteAllText(corruptPath, "{ invalid json !!!");

        var guard = PathSafetyGuard.LoadFromFile(corruptPath);

        Assert.True(guard.IsFailClosed);
        var decision = guard.Check(Path.Combine(_tempDir, "file.txt"), DeletionScope.UserConfirmedDuplicates);
        Assert.False(decision.IsAllowed);
        Assert.Equal(SafetyReasonCode.ConfigUnavailable, decision.ReasonCode);
    }

    [Fact]
    public void InvalidConfig_ZeroVersionOrEmptyLists_FailsClosed()
    {
        var invalidPath = Path.Combine(_tempDir, "invalid.json");
        File.WriteAllText(invalidPath, """
            {
              "version": 0,
              "protectedFolders": [],
              "systemExtensions": [],
              "supportedScopes": []
            }
            """);

        var guard = PathSafetyGuard.LoadFromFile(invalidPath);
        Assert.True(guard.IsFailClosed);
        Assert.Equal(SafetyReasonCode.ConfigUnavailable, guard.Check(@"D:\Temp\a.tmp", DeletionScope.AutoCleaner).ReasonCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyOrWhitespacePath_IsRejected(string path)
    {
        var decision = _realGuard.Check(path, DeletionScope.UserConfirmedDuplicates);
        Assert.False(decision.IsAllowed);
        Assert.Equal(SafetyReasonCode.EmptyPath, decision.ReasonCode);
    }

    [Theory]
    [InlineData("relative\\file.txt")]
    [InlineData("..\\Windows\\System32\\cmd.exe")]
    [InlineData("file.tmp")]
    public void RelativePath_IsRejected(string path)
    {
        var decision = _realGuard.Check(path, DeletionScope.AutoCleaner);
        Assert.False(decision.IsAllowed);
        Assert.Equal(SafetyReasonCode.RelativePath, decision.ReasonCode);
    }

    [Theory]
    [InlineData(@"\\?\D:\Temp\a.tmp")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\.\C:\Temp\a.tmp")]
    public void DevicePath_IsRejectedByDefault(string path)
    {
        var decision = _realGuard.Check(path, DeletionScope.UserConfirmedDuplicates);
        Assert.False(decision.IsAllowed);
        Assert.Equal(SafetyReasonCode.DevicePathRejected, decision.ReasonCode);
    }

    [Fact]
    public void ExtendedDevicePath_AllowedOnlyWithFlag_AndStillBlocksProtectedPaths()
    {
        var ctx = new SafetyCheckContext { AllowExtendedDevicePathForLongRecycleBin = true };

        var safe = _realGuard.Check(@"\\?\D:\Work\cache.tmp", DeletionScope.UserConfirmedDuplicates, ctx);
        Assert.True(safe.IsAllowed);

        var protectedWin = _realGuard.Check(@"\\?\C:\Windows\System32\kernel32.dll", DeletionScope.UserConfirmedDuplicates, ctx);
        Assert.False(protectedWin.IsAllowed);
        Assert.Equal(SafetyReasonCode.ProtectedFolder, protectedWin.ReasonCode);

        var dotDevice = _realGuard.Check(@"\\.\PhysicalDrive0", DeletionScope.UserConfirmedDuplicates, ctx);
        Assert.False(dotDevice.IsAllowed);
        Assert.Equal(SafetyReasonCode.DevicePathRejected, dotDevice.ReasonCode);
    }

    [Theory]
    [InlineData(@"\\server\c$\somefile.tmp")]
    [InlineData(@"\\server\admin$\system32\file.tmp")]
    [InlineData(@"\\server\share\Windows\temp.tmp")]
    public void UncToProtected_IsRejected(string path)
    {
        var decision = _realGuard.Check(path, DeletionScope.UserConfirmedDuplicates);
        Assert.False(decision.IsAllowed);
        Assert.Equal(SafetyReasonCode.UncProtectedPath, decision.ReasonCode);
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"D:\")]
    [InlineData(@"C:\Windows\temp.tmp")]
    [InlineData(@"C:\Program Files\App\data.tmp")]
    [InlineData(@"C:\Program Files (x86)\App\data.tmp")]
    [InlineData(@"C:\ProgramData\App\data.tmp")]
    [InlineData(@"C:\Recovery\something.tmp")]
    [InlineData(@"C:\PerfLogs\trace.tmp")]
    [InlineData(@"C:\$WinREAgent\scratch.tmp")]
    [InlineData(@"D:\$Recycle.Bin\S-1-5-21\file.tmp")]
    [InlineData(@"D:\System Volume Information\meta.tmp")]
    [InlineData(@"C:\Boot\bcd.tmp")]
    [InlineData(@"C:\EFI\Microsoft\boot.tmp")]
    [InlineData(@"C:\MSOCache\All Users\x.tmp")]
    [InlineData(@"C:\WinSxS\amd64\x.tmp")]
    public void AlwaysBlockedLocations_BlockedInEveryScope(string path)
    {
        var ctx = new SafetyCheckContext
        {
            UserConfirmedItem = true,
            UserAddedRoots = [@"C:\", @"D:\"]
        };

        foreach (var scope in Enum.GetValues<DeletionScope>())
        {
            var decision = _realGuard.Check(path, scope, ctx);
            Assert.False(decision.IsAllowed, $"Expected '{path}' to be blocked in scope {scope}");
            Assert.True(
                decision.ReasonCode is SafetyReasonCode.DriveRootBlocked or SafetyReasonCode.ProtectedFolder,
                $"Unexpected reason {decision.ReasonCode} for '{path}'");
        }
    }

    [Theory]
    [InlineData(".dll")]
    [InlineData(".exe")]
    [InlineData(".sys")]
    [InlineData(".msi")]
    [InlineData(".cab")]
    [InlineData(".cat")]
    [InlineData(".ocx")]
    [InlineData(".drv")]
    [InlineData(".evtx")]
    [InlineData(".etl")]
    [InlineData(".mui")]
    [InlineData(".winmd")]
    public void SystemExtensions_AlwaysBlockedInAutoCleaner(string ext)
    {
        var path = Path.Combine(@"D:\Scratch", "file" + ext);
        var ctx = new SafetyCheckContext { UserConfirmedItem = true, UserAddedRoots = [@"D:\Scratch"] };

        var decision = _realGuard.Check(path, DeletionScope.AutoCleaner, ctx);
        Assert.False(decision.IsAllowed);
        Assert.Equal(SafetyReasonCode.SystemExtension, decision.ReasonCode);
    }

    [Theory]
    [InlineData(DeletionScope.UserConfirmedDuplicates)]
    [InlineData(DeletionScope.UserConfirmedCompare)]
    [InlineData(DeletionScope.UserConfirmedSync)]
    public void ExtensionException_RequiresAllFourConditions(DeletionScope scope)
    {
        var userRoot = Path.Combine(_tempDir, "UserAddedRoot");
        var fileInRoot = Path.Combine(userRoot, "plugin.dll");
        var fileOutsideRoot = Path.Combine(_tempDir, "Other", "plugin.dll");

        // Missing UserConfirmedItem -> blocked
        var noConfirm = _realGuard.Check(fileInRoot, scope, new SafetyCheckContext
        {
            UserConfirmedItem = false,
            UserAddedRoots = [userRoot]
        });
        Assert.False(noConfirm.IsAllowed);
        Assert.Equal(SafetyReasonCode.UserConfirmationRequired, noConfirm.ReasonCode);

        // Missing UserAddedRoots / outside root -> blocked
        var outsideRoot = _realGuard.Check(fileOutsideRoot, scope, new SafetyCheckContext
        {
            UserConfirmedItem = true,
            UserAddedRoots = [userRoot]
        });
        Assert.False(outsideRoot.IsAllowed);
        Assert.Equal(SafetyReasonCode.NotUnderUserAddedRoot, outsideRoot.ReasonCode);

        // Under always-blocked path -> still blocked even with confirm + root
        var underProtected = _realGuard.Check(@"C:\Windows\System32\kernel32.dll", scope, new SafetyCheckContext
        {
            UserConfirmedItem = true,
            UserAddedRoots = [@"C:\"]
        });
        Assert.False(underProtected.IsAllowed);
        Assert.Equal(SafetyReasonCode.ProtectedFolder, underProtected.ReasonCode);

        // All 4 conditions met -> allowed!
        var allowed = _realGuard.Check(fileInRoot, scope, new SafetyCheckContext
        {
            UserConfirmedItem = true,
            UserAddedRoots = [userRoot]
        });
        Assert.True(allowed.IsAllowed);
        Assert.Equal(SafetyReasonCode.AllowedExtensionException, allowed.ReasonCode);
    }

    [Theory]
    [InlineData("Documents")]
    [InlineData("Desktop")]
    [InlineData("Pictures")]
    [InlineData("Videos")]
    [InlineData("Music")]
    [InlineData("Downloads")]
    [InlineData("OneDrive")]
    [InlineData(".ssh")]
    [InlineData(".git")]
    [InlineData(".gnupg")]
    public void AutoCleaner_BlocksPersonalFoldersUnderUserProfile(string folder)
    {
        var path = Path.Combine(_fakeProfile, folder, "sample.tmp");
        var decision = _realGuard.Check(path, DeletionScope.AutoCleaner);
        Assert.False(decision.IsAllowed);
        Assert.Equal(SafetyReasonCode.AutoCleanerPersonalFolder, decision.ReasonCode);
    }

    [Fact]
    public void AutoCleaner_BlocksOtherUserProfileFolders_AllowsConfiguredTempAndBrowserCache()
    {
        var arbitrary = Path.Combine(_fakeProfile, "Projects", "notes.tmp");
        var blocked = _realGuard.Check(arbitrary, DeletionScope.AutoCleaner);
        Assert.False(blocked.IsAllowed);
        Assert.Equal(SafetyReasonCode.AutoCleanerOutsideUserAllowList, blocked.ReasonCode);

        var tempFile = Path.Combine(_fakeProfile, "AppData", "Local", "Temp", "x.tmp");
        Assert.True(_realGuard.Check(tempFile, DeletionScope.AutoCleaner).IsAllowed);

        var edgeCache = Path.Combine(_fakeProfile, "AppData", "Local", "Microsoft", "Edge", "User Data", "Default", "Cache", "f_0001");
        Assert.True(_realGuard.Check(edgeCache, DeletionScope.AutoCleaner).IsAllowed);
    }

    [Fact]
    public void ReparsePoint_SkipDuringScan_AndBlockInAutoCleaner_AndProtectTarget()
    {
        var targetDir = Path.Combine(_tempDir, "RealTarget");
        var linkDir = Path.Combine(_tempDir, "LinkDir");
        Directory.CreateDirectory(targetDir);
        File.WriteAllText(Path.Combine(targetDir, "keep.txt"), "important");

        var createdLink = TryCreateDirectoryJunction(linkDir, targetDir);
        if (!createdLink)
        {
            // Skip only if environment disallows link creation.
            return;
        }

        Assert.True(_realGuard.IsReparsePoint(linkDir));
        Assert.True(_realGuard.ShouldSkipDuringScan(linkDir, out var skipReason));
        Assert.NotNull(skipReason);

        var autoClean = _realGuard.Check(linkDir, DeletionScope.AutoCleaner);
        Assert.False(autoClean.IsAllowed);
        Assert.Equal(SafetyReasonCode.ReparsePointBlockedInAutoCleaner, autoClean.ReasonCode);

        var userConfirmNoFlag = _realGuard.Check(linkDir, DeletionScope.UserConfirmedDuplicates, new SafetyCheckContext
        {
            IsLinkObjectDeletion = true,
            UserConfirmedItem = false
        });
        Assert.False(userConfirmNoFlag.IsAllowed);
        Assert.Equal(SafetyReasonCode.UserConfirmationRequired, userConfirmNoFlag.ReasonCode);

        var userConfirmAllowed = _realGuard.Check(linkDir, DeletionScope.UserConfirmedDuplicates, new SafetyCheckContext
        {
            IsLinkObjectDeletion = true,
            UserConfirmedItem = true
        });
        Assert.True(userConfirmAllowed.IsAllowed);
        Assert.Equal(SafetyReasonCode.AllowedLinkObjectDeletion, userConfirmAllowed.ReasonCode);

        // Link targeting an always-blocked folder must be blocked even for user-confirmed link deletion.
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var protectedLink = Path.Combine(_tempDir, "LinkToWindows");
        if (TryCreateDirectoryJunction(protectedLink, winDir))
        {
            var blockedProtectedTarget = _realGuard.Check(protectedLink, DeletionScope.UserConfirmedDuplicates, new SafetyCheckContext
            {
                IsLinkObjectDeletion = true,
                UserConfirmedItem = true
            });
            Assert.False(blockedProtectedTarget.IsAllowed);
            Assert.Equal(SafetyReasonCode.ReparsePointTargetProtected, blockedProtectedTarget.ReasonCode);
        }
    }

    [Fact]
    public void ReasonCodeCounts_AreAggregatedCorrectly()
    {
        var guard = PathSafetyGuard.LoadFromFile(
            Path.Combine(AppContext.BaseDirectory, "config", "safety-rules.json"),
            userProfileOverride: _fakeProfile);

        guard.Check("", DeletionScope.AutoCleaner);
        guard.Check("   ", DeletionScope.AutoCleaner);
        guard.Check(@"C:\Windows\a.tmp", DeletionScope.AutoCleaner);

        var counts = guard.GetReasonCounts();
        Assert.Equal(2, counts[SafetyReasonCode.EmptyPath]);
        Assert.Equal(1, counts[SafetyReasonCode.ProtectedFolder]);
    }

    [Fact]
    public void SystemFileFilter_UsesRealSafetyRulesConfig()
    {
        Assert.True(SystemFileFilter.IsProtectedFolderName("WinSxS"));
        Assert.True(SystemFileFilter.IsProtectedFolderName("MSOCache"));
        Assert.True(SystemFileFilter.IsProtectedFolderName("EFI"));
        Assert.True(SystemFileFilter.IsWindowsSystemExcludedFolderName("$Recycle.Bin"));
        Assert.True(SystemFileFilter.IsWindowsSystemExcludedFolderName("System Volume Information"));
        Assert.Equal("cloud file, not on this PC", SystemFileFilter.CloudPlaceholderDisplayText);
    }

    private static bool TryCreateDirectoryJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit(5000);
            return proc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }
}
