using SmartDiskHub.Infrastructure;
using Xunit;

namespace SmartDiskHub.Tests;

public sealed class FolderComparisonTests : IDisposable
{
    private readonly string _tempRoot=Path.Combine(Path.GetTempPath(),"SmartDiskHubCompareTests_"+Guid.NewGuid().ToString("N"));

    public FolderComparisonTests()=>Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try { if(Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot,true); } catch { }
    }

    [Fact]
    public async Task CompareAsync_FindsExactRenamedDifferentAndUniqueFiles()
    {
        var a=Path.Combine(_tempRoot,"FolderA");
        var b=Path.Combine(_tempRoot,"FolderB");
        Directory.CreateDirectory(Path.Combine(a,"Sub"));
        Directory.CreateDirectory(Path.Combine(b,"Moved"));

        await File.WriteAllTextAsync(Path.Combine(a,"same.txt"),"identical-data");
        await File.WriteAllTextAsync(Path.Combine(b,"same.txt"),"identical-data");

        await File.WriteAllTextAsync(Path.Combine(a,"Sub","photo.bin"),"EXACT-RENAMED-BYTES");
        await File.WriteAllTextAsync(Path.Combine(b,"Moved","photo-copy.bin"),"EXACT-RENAMED-BYTES");

        await File.WriteAllTextAsync(Path.Combine(a,"notes.txt"),"AAAA");
        await File.WriteAllTextAsync(Path.Combine(b,"notes.txt"),"BBBB");

        await File.WriteAllTextAsync(Path.Combine(a,"only-a.txt"),"unique-to-a");
        await File.WriteAllTextAsync(Path.Combine(b,"only-b.txt"),"unique-to-b");

        var service=new FolderComparisonService();
        var summary=await service.CompareAsync(a,b,new FolderCompareOptions(FolderCompareMode.ExactContent,true,true),null,CancellationToken.None);

        Assert.Equal(2,summary.DuplicateCount);
        Assert.Equal(1,summary.DifferentCount);
        Assert.Equal(1,summary.OnlyInACount);
        Assert.Equal(1,summary.OnlyInBCount);
        Assert.Contains(summary.Items,x=>x.Kind==FolderCompareMatchKind.Duplicate && !x.RenamedOrMoved && x.RelativePathA=="same.txt");
        Assert.Contains(summary.Items,x=>x.Kind==FolderCompareMatchKind.Duplicate && x.RenamedOrMoved && x.RelativePathA=="Sub/photo.bin" && x.RelativePathB=="Moved/photo-copy.bin");
        Assert.Contains(summary.Items,x=>x.Kind==FolderCompareMatchKind.DifferentContent && x.RelativePathA=="notes.txt");
        Assert.Contains(summary.Items,x=>x.Kind==FolderCompareMatchKind.OnlyInA && x.RelativePathA=="only-a.txt");
        Assert.Contains(summary.Items,x=>x.Kind==FolderCompareMatchKind.OnlyInB && x.RelativePathB=="only-b.txt");
    }

    [Fact]
    public async Task CompareAsync_NameAndSizeMode_DoesNotDetectRenamedOrSameSizeDiffs()
    {
        var a=Path.Combine(_tempRoot,"MetaA");
        var b=Path.Combine(_tempRoot,"MetaB");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);

        await File.WriteAllTextAsync(Path.Combine(a,"doc.txt"),"1234");
        await File.WriteAllTextAsync(Path.Combine(b,"doc.txt"),"5678");
        await File.WriteAllTextAsync(Path.Combine(a,"alpha.txt"),"hello");
        await File.WriteAllTextAsync(Path.Combine(b,"beta.txt"),"hello");

        var service=new FolderComparisonService();
        var summary=await service.CompareAsync(a,b,new FolderCompareOptions(FolderCompareMode.NameAndSize),null,CancellationToken.None);

        Assert.Equal(1,summary.DuplicateCount);
        Assert.All(summary.Items.Where(x=>x.Kind==FolderCompareMatchKind.Duplicate),x=>Assert.False(x.VerifiedContent));
        Assert.Equal(1,summary.OnlyInACount);
        Assert.Equal(1,summary.OnlyInBCount);
    }

    [Fact]
    public async Task CompareAsync_RejectsSameOrNestedFolders()
    {
        var a=Path.Combine(_tempRoot,"Root");
        var nested=Path.Combine(a,"Child");
        Directory.CreateDirectory(nested);
        var service=new FolderComparisonService();

        await Assert.ThrowsAsync<IOException>(()=>service.CompareAsync(a,a,new FolderCompareOptions(),null,CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(()=>service.CompareAsync(a,nested,new FolderCompareOptions(),null,CancellationToken.None));
    }

    [Fact]
    public async Task CompareAsync_RespectsIncludeSubfoldersFalse()
    {
        var a=Path.Combine(_tempRoot,"FlatA");
        var b=Path.Combine(_tempRoot,"FlatB");
        Directory.CreateDirectory(Path.Combine(a,"Sub"));
        Directory.CreateDirectory(Path.Combine(b,"Sub"));
        await File.WriteAllTextAsync(Path.Combine(a,"top.txt"),"same");
        await File.WriteAllTextAsync(Path.Combine(b,"top.txt"),"same");
        await File.WriteAllTextAsync(Path.Combine(a,"Sub","deep.txt"),"same");
        await File.WriteAllTextAsync(Path.Combine(b,"Sub","deep.txt"),"same");

        var service=new FolderComparisonService();
        var summary=await service.CompareAsync(a,b,new FolderCompareOptions(IncludeSubfolders:false),null,CancellationToken.None);

        Assert.Equal(1,summary.DuplicateCount);
        Assert.Equal(0,summary.OnlyInACount);
        Assert.Equal(0,summary.OnlyInBCount);
    }

    [Fact]
    public async Task CompareAsync_DetectsSameSizeDifferentContentInsidePrefixAndMiddle()
    {
        var a=Path.Combine(_tempRoot,"LargeA");
        var b=Path.Combine(_tempRoot,"LargeB");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);

        var bytesA=new byte[20_000];
        var bytesB=new byte[20_000];
        bytesA[10_000]=1;
        bytesB[10_000]=2;
        await File.WriteAllBytesAsync(Path.Combine(a,"big.bin"),bytesA);
        await File.WriteAllBytesAsync(Path.Combine(b,"big.bin"),bytesB);

        var service=new FolderComparisonService();
        var summary=await service.CompareAsync(a,b,new FolderCompareOptions(FolderCompareMode.ExactContent),null,CancellationToken.None);

        Assert.Equal(0,summary.DuplicateCount);
        Assert.Equal(1,summary.DifferentCount);
    }
}
