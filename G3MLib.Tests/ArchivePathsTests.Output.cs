using System.IO.Compression;
using G3MLib.Packages;

namespace G3MLib.Tests;

public sealed partial class ArchivePathsTests
{
    [Fact]
    public async Task AChangeWhileSigningIsNotOverwritten()
    {
        using var dir = new TempDir();
        var file = dir.File("game.apk");
        WriteEntries(file, ("assets/game.droid", "old"));
        using var paths = new ArchivePaths(TestContext.Current.CancellationToken)
        {
            SigningKey = () =>
            {
                using var other = ZipFile.Open(file, ZipArchiveMode.Update);
                other.CreateEntry("concurrent");
                return ApkPackage.SigningPem(dir.File("local.pem"));
            }
        };
        File.WriteAllText(paths.Output(file), "new");
        await Assert.ThrowsAsync<IOException>(paths.CommitAsync);
        using var built = ZipFile.OpenRead(file);
        Assert.NotNull(built.GetEntry("concurrent"));
        Assert.Equal("old", ReadEntry(built, "assets/game.droid"));
    }

    [Fact]
    public async Task AChangeWithTheSameTimeAndLengthIsNotOverwritten()
    {
        using var dir = new TempDir();
        var file = dir.File("same.zip");
        WriteEntries(file, ("data.win", "one"));
        var before = new FileInfo(file);
        var time = before.LastWriteTimeUtc;
        using var paths = Open();
        File.WriteAllText(paths.Output(file), "new");
        var other = dir.File("other.zip");
        WriteEntries(other, ("data.win", "two"));
        File.Move(other, file, overwrite: true);
        File.SetLastWriteTimeUtc(file, time);
        Assert.Equal(before.Length, new FileInfo(file).Length);
        await Assert.ThrowsAsync<IOException>(paths.CommitAsync);
        using var built = ZipFile.OpenRead(file);
        Assert.Equal("two", ReadEntry(built, "data.win"));
    }

    [Fact]
    public async Task TwoEntriesCannotShareOneStagedFile()
    {
        using var dir = new TempDir();
        var file = dir.File("case.zip");
        WriteEntries(file, ("D/data.win", "first"), ("d/data.win", "second"));
        using var paths = Open();
        var first = paths.Output(file + "/D/data.win");
        var otherFolder = Path.Join(Path.GetDirectoryName(first), "..", "d");
        if (Directory.Exists(otherFolder))
            Assert.Throws<InvalidDataException>(() => paths.Output(file + "/d/data.win"));
        File.WriteAllText(first, "ONE");
        if (File.Exists(Path.Join(otherFolder, "data.win")))
            Assert.Throws<InvalidDataException>(() => paths.Output(file + "/d/data.win"));
        else
            File.WriteAllText(paths.Output(file + "/d/data.win"), "TWO");
        await paths.CommitAsync(TestContext.Current.CancellationToken);
        using var built = ZipFile.OpenRead(file);
        Assert.Equal("ONE", ReadEntry(built, "D/data.win"));
    }

    [Theory]
    [InlineData("dir.zip")]
    [InlineData("dir.zip(1)")]
    [InlineData("dir.7z")]
    public async Task AnArchiveNameCanBeAFolderInsideAZip(string folder)
    {
        using var dir = new TempDir();
        var file = dir.File("outer.zip");
        var entry = folder + "/data.win";
        WriteEntries(file, (entry, "old"));
        using var paths = Open();
        Assert.Equal("old", File.ReadAllText(paths.Input(file + "/" + entry)));
        Assert.Equal([entry], paths.ListEntries(file + "/" + folder));
        File.WriteAllText(paths.Output(file + "/" + entry), "new");
        File.WriteAllText(paths.Output(file + "/" + folder + "/extra"), "added");
        await paths.CommitAsync(TestContext.Current.CancellationToken);
        using var built = ZipFile.OpenRead(file);
        Assert.Equal(2, built.Entries.Count);
        Assert.Equal("new", ReadEntry(built, entry));
        Assert.Equal("added", ReadEntry(built, folder + "/extra"));
    }

    [Fact]
    public async Task ANewEntryCanGoIntoAnEmptyFolderNamedLikeAZip()
    {
        using var dir = new TempDir();
        var file = dir.File("outer.zip");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create)) zip.CreateEntry("empty.zip/");
        using var paths = Open();
        File.WriteAllText(paths.Output(file + "/empty.zip/data.win"), "new");
        await paths.CommitAsync(TestContext.Current.CancellationToken);
        using var built = ZipFile.OpenRead(file);
        Assert.Equal("new", ReadEntry(built, "empty.zip/data.win"));
    }

    [Fact]
    public async Task ReadingAndWritingMatchTheWholeEntryBeforeItsFolders()
    {
        using var dir = new TempDir();
        var file = dir.File("case.zip");
        WriteEntries(file, ("one/file.win", "old"), ("ONE/other.win", "keep"));
        using var paths = Open();
        var path = file + "/ONE/file.win";
        Assert.Equal("old", File.ReadAllText(paths.Input(path)));
        File.WriteAllText(paths.Output(path), "new");
        await paths.CommitAsync(TestContext.Current.CancellationToken);
        using var built = ZipFile.OpenRead(file);
        Assert.Equal(2, built.Entries.Count);
        Assert.Equal("new", ReadEntry(built, "one/file.win"));
    }

    [Fact]
    public void AParenthesizedPartOfAMissingFileNameIsLiteral()
    {
        using var dir = new TempDir();
        var file = dir.File("missing.zip(2).txt");
        using var paths = Open();
        Assert.Equal(file, paths.Input(file));
        Assert.Equal(file, ArchivePaths.Mask(file));
        Assert.DoesNotContain("private", ArchivePaths.Mask("Unknown argument 'file.zip(private)'."), StringComparison.Ordinal);
        Assert.DoesNotContain("private", ArchivePaths.Mask("Cannot open file.zip(private). Try again"), StringComparison.Ordinal);
    }

    [Fact]
    public void AnArchiveInAFolderNamedLikeAnArchiveIsTakenAsAFile()
    {
        using var dir = new TempDir();
        var inner = dir.File("inner.zip");
        Zip(inner, "data.win");
        var outer = dir.File("outer.zip");
        using (var zip = ZipFile.Open(outer, ZipArchiveMode.Create)) zip.CreateEntryFromFile(inner, "mods.zip/inner.zip");
        using var paths = Open();
        Assert.Equal("inner.zip", Path.GetFileName(paths.Input(outer + "/mods.zip/inner.zip", asFile: true)));
        Assert.Equal("data.win", Path.GetFileName(paths.Input(outer + "/mods.zip/inner.zip")));
    }
}
