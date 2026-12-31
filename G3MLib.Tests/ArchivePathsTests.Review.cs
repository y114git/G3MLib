using System.Buffers.Binary;
using System.IO.Compression;
using G3MLib.Packages;

namespace G3MLib.Tests;

public sealed partial class ArchivePathsTests
{
    [Theory]
    [InlineData("res/aux.xml")]
    [InlineData("res/dot.")]
    [InlineData("res/a:b")]
    [InlineData("../evil")]
    public async Task AnUnsafeNameIsRefusedOnlyWhenItWouldBeWritten(string unsafeName)
    {
        using var dir = new TempDir();
        var apk = dir.File("shrunk.apk");
        WriteEntries(apk, ("assets/game.droid", "old"), (unsafeName, "resource"));

        using (var paths = Signing(dir))
        {
            Assert.Contains(unsafeName, paths.ListEntries(apk));
            Assert.Equal("old", File.ReadAllText(paths.Input(apk)));
            Assert.Throws<InvalidDataException>(() => paths.Input(apk, directory: true));
            Assert.Throws<InvalidDataException>(() => paths.Input(apk + "/" + unsafeName));
            File.WriteAllText(paths.Output(apk + "/assets/game.droid"), "new");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        using var built = ZipFile.OpenRead(apk);
        Assert.Equal("new", ReadEntry(built, "assets/game.droid"));
        Assert.Equal("resource", ReadEntry(built, unsafeName));
    }

    [Fact]
    public async Task LinksAndDoubledNamesAreRefusedOnlyWhenAskedFor()
    {
        using var dir = new TempDir();
        var file = dir.File("mixed.zip");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            AddEntry(zip, "game/data.win", "data", CompressionLevel.Optimal);
            AddEntry(zip, "other/twice", "1", CompressionLevel.Optimal);
            AddEntry(zip, "other/twice", "2", CompressionLevel.Optimal);
            var link = zip.CreateEntry("other/link");
            link.ExternalAttributes = unchecked((int)0xA1FF0000);
            using var writer = new StreamWriter(link.Open());
            writer.Write("/etc/passwd");
        }

        using (var paths = Open())
        {
            Assert.Equal("data", File.ReadAllText(paths.Input(file)));
            Assert.Throws<InvalidDataException>(() => paths.Input(file + "/other/link"));
            Assert.Throws<InvalidDataException>(() => paths.Input(file + "/other/twice"));
            File.WriteAllText(paths.Output(file + "/game/data.win"), "new");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        foreach (var name in new[] { "other/link", "other/twice" })
        {
            var before = File.ReadAllBytes(file);
            using var paths = Open();
            File.WriteAllText(paths.Output(file + "/" + name), "over");
            await Assert.ThrowsAsync<InvalidDataException>(paths.CommitAsync);
            Assert.Equal(before, File.ReadAllBytes(file));
        }
    }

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

    // Made with py7zr, one solid block: a/data.win, a/audiogroup1.dat, a/audiogroup2.dat, other/skip.txt, a/z.txt.
    [Fact]
    public async Task ReadsAndEditsSeveralFilesOfASolidSevenZip()
    {
        using var dir = new TempDir();
        var file = dir.File("solid.7z");
        File.WriteAllBytes(file, Convert.FromBase64String("N3q8ryccAAQazXMc0wAAAAAAAAAWAAAAAAAAAHcC2PoBABdzb2xpZCBkYXRhb25ldHdvc2tpcGxhc3QA4AEZAK9dAACBMweuD8/Hr2gP1GpefeXX3Qg9eTikvyId0jYIAPQBkZcmdcLuBl4xokLumTtvP6zPsiJUNIIpoIzdPIZgc3l5F1CuTUhhc+FVCGD9VjgIDjtVCnWi+Q0UUHQupcDhsJVQHYJ1GEKEbUyCHuCDiesZ54mB1FuS5PN7yPJeAnYiugayKxQBacYDj2mc73UnpPN3J+GLUNIuBS4fnAApFapFFT+ZYVlDdoJsQucAAAAAFwYcAQmAtwAHCwEAASEhARgMgRoAAA=="));
        using var paths = Open();
        var data = paths.Input(file);
        var folder = Path.GetDirectoryName(data);
        Assert.Equal("solid data", File.ReadAllText(data));
        Assert.Equal("one", File.ReadAllText(Path.Join(folder, "audiogroup1.dat")));
        Assert.Equal("two", File.ReadAllText(Path.Join(folder, "audiogroup2.dat")));
        Assert.Equal("last", File.ReadAllText(Path.Join(folder, "z.txt")));
        paths.Remove(file + "/a/audiogroup1.dat");
        paths.Rename(file + "/a/z.txt", "other/z.txt");
        await paths.CommitAsync(TestContext.Current.CancellationToken);

        using var edited = Open();
        Assert.Equal(["a/audiogroup2.dat", "a/data.win", "other/skip.txt", "other/z.txt"], edited.ListEntries(file).Order(StringComparer.Ordinal));
        Assert.Equal("skip", File.ReadAllText(edited.Input(file + "/other/skip.txt")));
        Assert.Equal("last", File.ReadAllText(edited.Input(file + "/other/z.txt")));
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

    [Fact]
    public async Task ReplacingAnArchiveKeepsItsUnixMode()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no file modes.");
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        var file = dir.File("mode.zip");
        WriteEntries(file, ("data.win", "old"));
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead;
        File.SetUnixFileMode(file, mode);
        using (var paths = Open())
        {
            File.WriteAllText(paths.Output(file + "/data.win"), "new");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(mode, File.GetUnixFileMode(file));
    }

    [Fact]
    public async Task AnApkReachedThroughALinkWithAnotherNameIsStillAnApk()
    {
        using var dir = new TempDir();
        var target = dir.File("blob.bin");
        WriteEntries(target, ("assets/game.droid", "old"));
        var link = dir.File("game.apk");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Links cannot be made here.");
        }

        using (var paths = Signing(dir))
        {
            File.WriteAllText(paths.Output(link + "/assets/game.droid"), "new");
            Assert.True(paths.HasApkOutput);
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        using var built = ZipFile.OpenRead(target);
        Assert.NotNull(built.GetEntry("META-INF/CERT.RSA"));
    }

    [Fact]
    public void ABareArchiveNeverPicksAnUnsafeNameToWrite()
    {
        using var dir = new TempDir();
        var file = dir.File("bad.zip");
        WriteEntries(file, ("../evil.win", "x"));
        using var paths = Open();
        Assert.Throws<InvalidDataException>(() => paths.Output(file));
        Assert.Throws<InvalidDataException>(() => paths.Input(file));
    }

    [Fact]
    public async Task FinishedResultsCanStillBeWrittenAfterACancel()
    {
        using var dir = new TempDir();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var paths = new ArchivePaths(cancel.Token);
        File.WriteAllText(paths.Output(dir.File("out.zip") + "/done.txt"), "done");
        cancel.Cancel();
        await paths.CommitAsync(TestContext.Current.CancellationToken);
        using var built = ZipFile.OpenRead(dir.File("out.zip"));
        Assert.Equal("done", ReadEntry(built, "done.txt"));
    }

    private static ArchivePaths Signing(TempDir dir) => new(TestContext.Current.CancellationToken)
    {
        SigningKey = () => ApkPackage.SigningPem(dir.File("key.pem"))
    };
}
