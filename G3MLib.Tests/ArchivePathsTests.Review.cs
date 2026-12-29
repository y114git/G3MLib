using System.Buffers.Binary;
using G3MLib.Packages;

namespace G3MLib.Tests;

public sealed partial class ArchivePathsTests
{
    [Fact]
    public void AnExistingFolderThatLooksLikeAPasswordWins()
    {
        using var dir = new TempDir();
        WriteEntries(dir.File("mod.zip"), ("data.win", "zip"));
        var folder = dir.File("mod.zip(1)");
        Directory.CreateDirectory(folder);
        var inner = Path.Join(folder, "data.win");
        File.WriteAllText(inner, "folder");
        using var paths = Open();
        Assert.Equal(folder, paths.Input(folder, directory: true));
        Assert.Equal(inner, paths.Input(inner));
        Assert.Equal(folder + "/new.win", paths.Output(folder + "/new.win"));
    }

    [Fact]
    public void ASpaceAfterAPasswordStillEndsItInAList() =>
        Assert.Equal(["a.zip(p,w)", "b.zip(q)", "c.win"], ArchivePaths.SplitList("a.zip(p,w) , b.zip(q) ,c.win"));

    [Fact]
    public void OnlyAHeldLockIsWaitedFor()
    {
        using var dir = new TempDir();
        var file = dir.File("lock");
        using var held = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var busy = Assert.Throws<IOException>(() => new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
        Assert.True(ArchivePaths.IsHeld(busy));
        Assert.False(ArchivePaths.IsHeld(new IOException("Read-only file system")));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(24)]
    [InlineData(42)]
    public void AZip64EntryIsRefusedAsSuch(int field)
    {
        using var dir = new TempDir();
        var file = dir.File("big.zip");
        WriteEntries(file, ("data.win", "x"));
        var bytes = File.ReadAllBytes(file);
        for (var i = 0; i < bytes.Length - 46; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i)) == 0x02014b50) bytes.AsSpan(i + field, 4).Fill(0xFF);
        }

        using var stream = new MemoryStream(bytes);
        Assert.Contains("ZIP64", Assert.Throws<InvalidDataException>(() => ZipRewrite.Read(stream)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SignatureNamesIgnoreCase()
    {
        foreach (var name in new[] { "META-INF/cert.sf", "META-INF/Cert.rsa", "meta-inf/manifest.mf" })
            Assert.True(ApkPackage.IsSignature(name), name);
    }
}
