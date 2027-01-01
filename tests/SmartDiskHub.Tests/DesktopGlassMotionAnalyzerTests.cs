using System.Windows.Media;
using SmartDiskHub.Desktop;
using SmartDiskHub.Desktop.Controls;
using SmartDiskHub.Desktop.Services;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class DesktopGlassMotionAnalyzerTests
{
    [Fact]
    public void GlassFallbackReason_IdentifiesExactTriggerRule()
    {
        Assert.Equal("Flat mode active",
            GlassBackdropService.EvaluateFallbackReason(false, false, true, true, 2, false));
        Assert.Equal("High Contrast is active",
            GlassBackdropService.EvaluateFallbackReason(true, true, true, true, 2, false));
        Assert.Equal("Performance mode is Low",
            GlassBackdropService.EvaluateFallbackReason(true, false, false, true, 2, false));
        Assert.Equal("RenderCapability.Tier < 2 (Tier 1)",
            GlassBackdropService.EvaluateFallbackReason(true, false, true, true, 1, false));
        Assert.Equal("Windows Transparency effects are off",
            GlassBackdropService.EvaluateFallbackReason(true, false, true, false, 2, false));
        Assert.Null(
            GlassBackdropService.EvaluateFallbackReason(true, false, true, true, 2, false));
        Assert.Null(
            GlassBackdropService.EvaluateFallbackReason(true, false, true, false, 2, true));
    }

    [Fact]
    public void MotionGate_DefaultsFullAndRespectsLowOrOffWithoutKillingReduced()
    {
        Motion.UpdateGate("Full", "Balanced");
        Assert.Equal(MotionMode.Full, Motion.CurrentMode);

        Motion.UpdateGate("Full", "Low");
        Assert.Equal(MotionMode.Reduced, Motion.CurrentMode);

        Motion.UpdateGate("Reduced", "High");
        Assert.Equal(MotionMode.Reduced, Motion.CurrentMode);

        Motion.UpdateGate("Off", "High");
        Assert.Equal(MotionMode.Off, Motion.CurrentMode);

        // Restore default
        Motion.UpdateGate("Full", "Balanced");
    }

    [Fact]
    public void AnalyzerCategoryPalette_ClassifiesAndResolvesExactColors()
    {
        Assert.Equal("Video", AnalyzerCategoryPalette.ClassifyFile("clip.mp4"));
        Assert.Equal("Images", AnalyzerCategoryPalette.ClassifyFile("photo.png"));
        Assert.Equal("Code", AnalyzerCategoryPalette.ClassifyFile("Program.cs"));
        Assert.Equal("Documents", AnalyzerCategoryPalette.ClassifyFile("report.pdf"));
        Assert.Equal("Apps", AnalyzerCategoryPalette.ClassifyFile("setup.exe"));
        Assert.Equal("Archives", AnalyzerCategoryPalette.ClassifyFile("backup.zip"));

        static Color Expected(string key, Color fallback) =>
            System.Windows.Application.Current?.TryFindResource(key) is Color c ? c : fallback;

        Assert.Equal(Expected("WarnColor", Color.FromRgb(0xF3, 0xA9, 0x5B)), AnalyzerCategoryPalette.GetColor("Video"));
        Assert.Equal(Expected("DangerColor", Color.FromRgb(0xF0, 0x70, 0x6A)), AnalyzerCategoryPalette.GetColor("Images"));
        Assert.Equal(Expected("SystemAppsColor", Color.FromRgb(0x8B, 0x97, 0xFF)), AnalyzerCategoryPalette.GetColor("Documents"));
        Assert.Equal(Expected("SuccessColor", Color.FromRgb(0x7E, 0xE2, 0xC4)), AnalyzerCategoryPalette.GetColor("Apps"));
        Assert.Equal(Color.FromRgb(0xE0, 0xB3, 0xFF), AnalyzerCategoryPalette.GetColor("Archives"));
        Assert.Equal(Expected("UncategorizedColor", Color.FromRgb(0x8E, 0x95, 0xA3)), AnalyzerCategoryPalette.GetColor("Mixed"));

        var mix = new Dictionary<string, long>
        {
            ["Apps"] = 400,
            ["Mixed"] = 500,
            ["Code"] = 100
        };
        var (dom, share) = AnalyzerCategoryPalette.ResolveDominant(mix, 1000);
        Assert.Equal("Apps", dom);
        Assert.True(share > 0.4);
    }
}
