using System.Windows.Shell;
using SmartDiskHub.Desktop.Services;
using SmartDiskHub.Desktop.Stores;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Part4ProgressTests
{
    [Fact]
    public void OperationProgressService_ThrottlesRapidUpdatesAccordingToMode()
    {
        var svc = new OperationProgressService { SynchronousDispatch = true };
        bool low = false;
        svc.ConfigureModeProvider(() => low);

        int notifications = 0;
        svc.OperationsChanged += () => notifications++;

        for (int i = 0; i < 50; i++)
            svc.Report(new OperationProgress("dup", AppPage.Duplicates, "Scanning", i * 2));

        // Rapid tight loop (< 10 ms) must throttle to 1 immediate update
        Assert.Equal(1, notifications);
        Assert.Equal(TaskbarItemProgressState.Normal, svc.TaskbarState);

        low = true;
        Assert.Equal(250, svc.MinIntervalMs);
        low = false;
        Assert.Equal(100, svc.MinIntervalMs);

        svc.Complete("dup");
        Assert.False(svc.IsVisible);
        Assert.Equal(TaskbarItemProgressState.None, svc.TaskbarState);
        Assert.Equal("Smart Disk HUB", svc.TraySummary);
    }

    [Fact]
    public void TrayService_FormatTooltipNeverExceeds63Chars()
    {
        var longText = "Smart Disk HUB · Indexing D:\\Very\\Long\\Nested\\Folder\\Structure\\With\\Many\\Characters (42%)";
        var formatted = TrayService.FormatTooltip(longText);
        Assert.True(formatted.Length <= 63, $"Tooltip length was {formatted.Length}");
        Assert.EndsWith("…", formatted);
    }
}
