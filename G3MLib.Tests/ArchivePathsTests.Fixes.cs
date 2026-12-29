using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using G3MLib.Packages;

namespace G3MLib.Tests;

public sealed partial class ArchivePathsTests
{
    private static ArchivePaths Open(string? password = null) => new(TestContext.Current.CancellationToken)
    {
        Password = password is null ? null : _ => password
    };

    [Fact]
    public async Task AStaleArchiveIsNotOverwrittenAndTwoSpellingsKeepBothChanges()
    {
        using var dir = new TempDir();
        var inner = dir.File("inner.zip");
        WriteEntries(inner, ("a", "old a"), ("b", "old b"));
        var outer = dir.File("outer.zip");
        using (var zip = ZipFile.Open(outer, ZipArchiveMode.Create)) zip.CreateEntryFromFile(inner, "inner.zip");

        using (var first = Open())
        using (var second = Open())
        {
            File.WriteAllText(first.Output(outer + "/inner.zip/a"), "new a");
            File.WriteAllText(second.Output(outer + "/inner.zip/b"), "new b");
            await first.CommitAsync(TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<IOException>(second.CommitAsync);
        }

        using (var paths = Open()) Assert.Equal("new a", File.ReadAllText(paths.Input(outer + "/inner.zip/a")));

        using (var paths = Open())
        {
            File.WriteAllText(paths.Output(outer + "/inner.zip/a"), "third a");
            File.WriteAllText(paths.Output(Path.Join(dir.Root, ".", "outer.zip") + "/inner.zip/b"), "third b");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        using (var paths = Open())
        {
            Assert.Equal("third a", File.ReadAllText(paths.Input(outer + "/inner.zip/a")));
            Assert.Equal("third b", File.ReadAllText(paths.Input(outer + "/inner.zip/b")));
        }
    }

    [Fact]
    public async Task NamesThatDifferOnlyByCaseAreNeverLostOrDoubled()
    {
        using var dir = new TempDir();
        var file = dir.File("case.zip");
        WriteEntries(file, ("assets/x", "lower"), ("assets/X", "upper"));
        using (var paths = Open())
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) Assert.Throws<InvalidDataException>(() => paths.Input(file + "/assets", directory: true));
            else Assert.Equal(2, Directory.GetFiles(paths.Input(file + "/assets", directory: true)).Length);
        }

        var pack = dir.File("pack.zip");
        WriteEntries(pack, ("pack/A.png", "old"));
        using (var paths = Open())
        {
            var folder = paths.Output(pack + "/PACK", directory: true);
            File.WriteAllText(Path.Join(folder, "a.png"), "new");
            File.WriteAllText(paths.Output(pack + "/Pack/b.png"), "b");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        using var built = ZipFile.OpenRead(pack);
        Assert.Equal(["pack/A.png", "pack/b.png"], built.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        Assert.Equal("new", ReadEntry(built, "pack/A.png"));
    }

    [Fact]
    public async Task RewritingAZipKeepsModesAndComments()
    {
        using var dir = new TempDir();
        var file = dir.File("game.zip");
        var mode = unchecked((int)0x81ED0000); // a Unix file with mode 0755
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            zip.Comment = "about the archive";
            var program = zip.CreateEntry("bin/game");
            (program.ExternalAttributes, program.Comment) = (mode, "the program");
            using (var writer = new StreamWriter(program.Open())) writer.Write("run");
            var data = zip.CreateEntry("data.win");
            data.ExternalAttributes = mode;
            using (var writer = new StreamWriter(data.Open())) writer.Write("old");
        }

        using (var paths = Open())
        {
            File.WriteAllText(paths.Output(file + "/data.win"), "new");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        using var built = ZipFile.OpenRead(file);
        Assert.Equal("about the archive", built.Comment);
        Assert.Equal(mode, built.GetEntry("bin/game")!.ExternalAttributes);
        Assert.Equal("the program", built.GetEntry("bin/game")!.Comment);
        Assert.Equal(mode, built.GetEntry("data.win")!.ExternalAttributes);
    }

    [Fact]
    public async Task RewritingKeepsNamesInAnOldEncodingAndEmptyFiles()
    {
        using var dir = new TempDir();
        var file = dir.File("old.zip");
        WriteEntries(file, ("caf_.txt", "old"), ("b_.txt", "kept"));
        // The names of a ZIP made by an older Windows tool: one byte in the system's code page, no UTF-8 mark.
        var bytes = File.ReadAllBytes(file);
        for (var i = 1; i < bytes.Length; i++)
        {
            if (bytes[i] == '_') bytes[i] = 0x82;
        }

        File.WriteAllBytes(file, bytes);
        using (var paths = Open())
        {
            var folder = paths.Input(file, directory: true);
            var name = Path.GetFileName(Assert.Single(Directory.GetFiles(folder, "caf*")));
            File.WriteAllText(paths.Output(file + "/" + name), "new");
            File.WriteAllText(paths.Output(file + "/empty"), "");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        using var stream = File.OpenRead(file);
        var entries = ZipRewrite.Read(stream);
        Assert.Equal(3, entries.Count);
        Assert.Equal(0x82, entries[0].OldName![3]);
        Assert.Equal(0x82, entries[1].OldName![1]);
        Assert.Equal(0, entries[2].Method);
    }

    [Fact]
    public async Task WholeNamesOnDiskWinOverPasswordSyntax()
    {
        using var dir = new TempDir();
        WriteEntries(dir.File("a.zip"), ("data.win", "a"));
        WriteEntries(dir.File("a.zip(b).zip"), ("data.win", "b"));
        using (var paths = Open())
        {
            Assert.Equal("b", File.ReadAllText(paths.Input(dir.File("a.zip(b).zip") + "/data.win")));
            File.WriteAllText(paths.Output(dir.File("a.zip(b).zip") + "/new.txt"), "n");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(dir.File("file.zip(2).txt"), paths.Output(dir.File("file.zip(2).txt")));
        }

        using var built = ZipFile.OpenRead(dir.File("a.zip(b).zip"));
        Assert.Equal("n", ReadEntry(built, "new.txt"));
    }

    [Fact]
    public void AnEntryBiggerThanItsDeclaredZeroSizeIsRefused()
    {
        using var dir = new TempDir();
        var file = dir.File("zero.zip");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            using var stream = zip.CreateEntry("data.win", CompressionLevel.NoCompression).Open();
            stream.Write(new byte[500]);
        }

        var bytes = File.ReadAllBytes(file);
        for (var i = 0; i < bytes.Length - 30; i++)
        {
            var signature = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i));
            if (signature == 0x04034b50) bytes.AsSpan(i + 22, 4).Clear();
            if (signature == 0x02014b50) bytes.AsSpan(i + 24, 4).Clear();
        }

        File.WriteAllBytes(file, bytes);
        using var paths = Open();
        Assert.Throws<InvalidDataException>(() => paths.Input(file + "/data.win"));
    }

    [Fact]
    public void ANameWithTheWordPasswordIsNotAPasswordError()
    {
        using var dir = new TempDir();
        var file = dir.File("two.zip");
        WriteEntries(file, ("password.win", "1"), ("data.win", "2"));
        using var paths = Open();
        Assert.Contains("password.win", Assert.Throws<InvalidDataException>(() => paths.Input(file)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnArchiveLeafCanBeTakenAsTheFileAndListsKeepPasswordCommas()
    {
        using var dir = new TempDir();
        var inner = dir.File("patch.zip");
        WriteEntries(inner, ("data.win", "inner data"));
        var outer = dir.File("outer.zip");
        using (var zip = ZipFile.Open(outer, ZipArchiveMode.Create)) zip.CreateEntryFromFile(inner, "patch.zip");

        using (var paths = Open())
        {
            Assert.Equal(File.ReadAllBytes(inner), File.ReadAllBytes(paths.Input(outer + "/patch.zip", asFile: true)));
            Assert.Equal(inner, paths.Input(inner, asFile: true));
            Assert.Equal(inner, paths.Output(inner, asFile: true));
            File.WriteAllText(paths.Output(outer + "/new.zip", asFile: true), "leaf");
            Assert.Throws<InvalidDataException>(() => paths.Output(dir.File("z.zip") + "(secret)/sub.zip", asFile: true));
            Assert.Throws<InvalidDataException>(() => paths.Output(dir.File("z.zip") + "(secret)", asFile: true));
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        using (var built = ZipFile.OpenRead(outer)) Assert.Equal("leaf", ReadEntry(built, "new.zip"));
        Assert.Equal(["a.zip(x,y)/p.g3mpatch", "b.7z(p)", "c.win"], ArchivePaths.SplitList("a.zip(x,y)/p.g3mpatch, b.7z(p),c.win"));
        Assert.Equal(["mod (1", "2).win", ""], ArchivePaths.SplitList("mod (1,2).win,"));
    }

    // Made with py7zr: sub/data.win holding "seven-encrypted", password "p w/7z", without and with encrypted names.
    [Theory]
    [InlineData("N3q8ryccAAT5P9o+lwAAAAAAAAAUAAAAAAAAAFFq4ghhE/01r5MsopHgQJr61oawGUJA/ZBbJbE55R3P/KJ9hgEAcgEEBgABCSAKAVGCc88ABwsBAAIkBvEHARJTDyYNTmXXG6KyxgR45f0vuZQhIQEYAQAMEw8ACAoBtIscawAABQERGwBzAHUAYgAvAGQAYQB0AGEALgB3AGkAbgAAABQKAQAAKDWof5fdARUGAQAggICBAAAAFwYgAQl3AAcLAQABISEBGAxzAAA=")]
    [InlineData("N3q8ryccAATr28spoAAAAAAAAAApAAAAAAAAADMYtg+T6+s3p9NeIY8Pqd9sLY0lWB2/Ke1rWd5sJxiMr2zQY/aD5gfDg7i7jXI0x9xKQ3B4D5YIXjXhPjNKWjZhZAMumnH2RssaQkBgXJAkjqjBgYZ52PHS6802Um9Z8EarmaTK7xETR2sE7EWZzzo5k+0Rf3hGwORg+JyhdGM7ilJIQGsZyu7ebdh9+Ho2/JtZPnR2p0NIIZO7srbaUtENNCteFwYgAQmAgAAHCwEAASQG8QcBElMP2FVZ6HdNQY/haZ88BzAfKAxzAAA=")]
    public void ReadsAnEncryptedSevenZip(string archive)
    {
        using var dir = new TempDir();
        var file = dir.File("locked.7z");
        File.WriteAllBytes(file, Convert.FromBase64String(archive));
        using (var paths = Open()) Assert.Equal("seven-encrypted", File.ReadAllText(paths.Input(file + "(p w/7z)/sub/data.win")));
        using (var paths = Open("p w/7z")) Assert.Equal("seven-encrypted", File.ReadAllText(paths.Input(file)));
        using (var paths = Open())
        {
            Assert.Equal("Incorrect archive password.", Assert.Throws<InvalidDataException>(() => paths.Input(file + "(no)/sub/data.win")).Message);
            Assert.Equal("Archive password required.", Assert.Throws<InvalidDataException>(() => paths.Input(file + "/sub/data.win")).Message);
        }
    }
}
