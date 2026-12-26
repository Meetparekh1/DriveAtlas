using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SmartDiskHub.Desktop.Services;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class Part3AppearanceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "SmartDiskHub-Part3-" + Guid.NewGuid().ToString("N"));

    public Part3AppearanceTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); }
        catch { }
    }

    [Fact]
    public void BackgroundImageService_RejectsOversizedFileBeforeDecode()
    {
        var bigPath = Path.Combine(_tempDir, "huge.png");
        using (var fs = File.Create(bigPath))
            fs.SetLength(BackgroundImageService.MaxFileSizeBytes + 1024);

        var ex = Assert.Throws<InvalidDataException>(() => BackgroundImageService.ValidateAndInspectHeader(bigPath));
        Assert.Contains("20 MB", ex.Message);
    }

    [Fact]
    public void BackgroundImageService_CopiesAndCleansUpOldBackgroundFiles()
    {
        var src1 = CreatePng("photo1.png", 32, 24);
        var src2 = CreatePng("photo2.png", 32, 24);

        var saved1 = BackgroundImageService.CopyToAppData(src1, _tempDir);
        Assert.True(File.Exists(saved1));
        Assert.Single(Directory.GetFiles(BackgroundImageService.BackgroundsFolder(_tempDir)));

        var saved2 = BackgroundImageService.CopyToAppData(src2, _tempDir);
        Assert.True(File.Exists(saved2));
        Assert.Single(Directory.GetFiles(BackgroundImageService.BackgroundsFolder(_tempDir)));

        BackgroundImageService.ClearAppDataBackgrounds(_tempDir);
        Assert.Empty(Directory.GetFiles(BackgroundImageService.BackgroundsFolder(_tempDir)));
    }

    [Fact]
    public void BackgroundImageService_AppliesExifOrientationRotation()
    {
        var bmp = BitmapSource.Create(40, 20, 96, 96, PixelFormats.Bgra32, null, new byte[40 * 20 * 4], 40 * 4);
        bmp.Freeze();

        var rotated90 = BackgroundImageService.ApplyExifOrientation(bmp, 6);
        Assert.Equal(20, rotated90.PixelWidth);
        Assert.Equal(40, rotated90.PixelHeight);

        var rotated180 = BackgroundImageService.ApplyExifOrientation(bmp, 3);
        Assert.Equal(40, rotated180.PixelWidth);
        Assert.Equal(20, rotated180.PixelHeight);
    }

    [Theory]
    [InlineData("On", true)]
    [InlineData("Off", false)]
    public void ThemeService_ResolveReduceTransparencyRespectsExplicitOverrides(string mode, bool expected)
    {
        Assert.Equal(expected, ThemeService.ResolveReduceTransparency(mode));
    }

    private string CreatePng(string name, int width, int height)
    {
        var path = Path.Combine(_tempDir, name);
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, new byte[width * height * 4], width * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
        return path;
    }
}
