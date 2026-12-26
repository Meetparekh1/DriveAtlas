using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SmartDiskHub.Desktop.Services;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Part2UiAndContrastTests
{
    [Theory]
    [InlineData(255, 255, 255, false)] // Solid white in Light
    [InlineData(255, 255, 255, true)]  // Solid white in Dark (worst-case bright bg)
    [InlineData(0, 0, 0, false)]       // Solid black in Light (worst-case dark bg)
    [InlineData(0, 0, 0, true)]        // Solid black in Dark
    public void EffectiveAppearance_Enforces45To1ContrastOnSolidExtremes(byte r, byte g, byte b, bool isDark)
    {
        var result = ContrastEnforcementService.EffectiveAppearance(
            Color.FromRgb(r, g, b),
            requestedOpacity: 0.40,
            requestedDim: 0.20,
            isDarkTheme: isDark);

        Assert.True(result.WorstContrastRatio >= 4.5,
            $"Contrast {result.WorstContrastRatio:F2} < 4.5 on rgb({r},{g},{b}) dark={isDark}");
        Assert.InRange(result.EffectiveOpacity, 0.40, 0.90);
        Assert.InRange(result.EffectiveDim, 0.0, 0.80);
    }

    [Fact]
    public void EffectiveAppearance_Enforces45To1ContrastOnBrightAndDarkPhotoBitmaps()
    {
        // Bright photo (mostly 245..255 with highlights)
        var brightBmp = CreateTestBitmap(64, 64, (x, y) => Color.FromRgb(245, 250, 255));
        var brightDarkMode = ContrastEnforcementService.EffectiveAppearance(
            brightBmp, Colors.White, new Rect(0, 0, 64, 64), 0.40, 0.15, isDarkTheme: true);
        Assert.True(brightDarkMode.WorstContrastRatio >= 4.5, $"Bright photo dark mode: {brightDarkMode.WorstContrastRatio:F2}");
        Assert.True(brightDarkMode.WasAdjusted);

        // Dark photo (mostly 10..20 with shadow)
        var darkBmp = CreateTestBitmap(64, 64, (x, y) => Color.FromRgb(10, 14, 20));
        var darkLightMode = ContrastEnforcementService.EffectiveAppearance(
            darkBmp, Colors.Black, new Rect(0, 0, 64, 64), 0.40, 0.35, isDarkTheme: false);
        Assert.True(darkLightMode.WorstContrastRatio >= 4.5, $"Dark photo light mode: {darkLightMode.WorstContrastRatio:F2}");
        Assert.True(darkLightMode.WasAdjusted);
    }

    private static BitmapSource CreateTestBitmap(int width, int height, Func<int, int, Color> pixelAt)
    {
        var stride = width * 4;
        var data = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var c = pixelAt(x, y);
                int idx = y * stride + x * 4;
                data[idx] = c.B;
                data[idx + 1] = c.G;
                data[idx + 2] = c.R;
                data[idx + 3] = 255;
            }
        }
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, data, stride);
        bmp.Freeze();
        return bmp;
    }
}
