using System.IO.Compression;
using System.Text;
using G3MLib.Modding.Logging;
using G3MLib.Packages;

namespace G3MLib.Tests;

public sealed partial class ArchivePathsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(14)]
    [InlineData(18)]
    [InlineData(22)]
    [InlineData(26)]
    [InlineData(28)]
    [InlineData(30)]
    public async Task AContradictoryLocalHeaderCannotDamageAnotherEntry(int field)
    {
        using var dir = new TempDir();
        var file = dir.File("bad.zip");
        WriteEntries(file, ("keep", "unchanged"), ("data.win", "old"));
        var bytes = File.ReadAllBytes(file);
        bytes[field]++;
        File.WriteAllBytes(file, bytes);
        using var paths = Open();
        File.WriteAllText(paths.Output(file + "/data.win"), "new");
        await Assert.ThrowsAsync<InvalidDataException>(paths.CommitAsync);
        Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    private sealed class StreamingZip : MemoryStream
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task AStreamedEntryCanBeCopiedWithoutItsDescriptor()
    {
        using var dir = new TempDir();
        var file = dir.File("streamed.zip");
        using var stream = new StreamingZip();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            AddEntry(zip, "keep", "unchanged", CompressionLevel.Optimal);
        var bytes = stream.ToArray();
        Assert.Equal(8, bytes[6] & 8);
        File.WriteAllBytes(file, bytes);
        using var paths = Open();
        File.WriteAllText(paths.Output(file + "/data.win"), "new");
        await paths.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, File.ReadAllBytes(file)[6] & 8);
        using var built = ZipFile.OpenRead(file);
        Assert.Equal("unchanged", ReadEntry(built, "keep"));
    }

    [Fact]
    public async Task AnAsciiNameDoesNotChangeTheEncodingOfItsComment()
    {
        using var dir = new TempDir();
        var file = dir.File("comment.zip");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create, Encoding.Latin1))
            zip.CreateEntry("keep").Comment = "café";
        using var paths = Open();
        File.WriteAllText(paths.Output(file + "/data.win"), "new");
        await paths.CommitAsync(TestContext.Current.CancellationToken);
        using var built = ZipFile.Open(file, ZipArchiveMode.Read, Encoding.Latin1);
        Assert.Equal("café", built.GetEntry("keep")!.Comment);
    }

    [Fact]
    public void ASizeAtTheZip64MarkerCannotBeWritten()
    {
        using var dir = new TempDir();
        var file = dir.File("marker.zip");
        WriteEntries(file, ("keep", "old"));
        using var source = File.OpenRead(file);
        var entry = Assert.Single(ZipRewrite.Read(source));
        using var output = new MemoryStream();
        var writer = new ZipRewrite(output);
        Assert.Throws<IOException>(() => writer.Copy(source, entry with { Size = uint.MaxValue }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void AStoredEntryWithTheWrongChecksumIsRefused()
    {
        using var dir = new TempDir();
        var file = dir.File("bad.zip");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
            AddEntry(zip, "data.win", "original", CompressionLevel.NoCompression);
        var bytes = File.ReadAllBytes(file);
        bytes[DataOffset(file, "data.win")] ^= 1;
        File.WriteAllBytes(file, bytes);
        using var paths = Open();
        Assert.Throws<InvalidDataException>(() => paths.Input(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateApkEntriesGiveOneWarning(bool write)
    {
        using var dir = new TempDir();
        var file = dir.File("game.apk");
        WriteEntries(file, ("assets/game.droid", "old"), ("other", "a"), ("other", "b"), ("other", "c"));
        var messages = new List<ModdingLogMessage>();
        using var log = LogService.BeginScope(messages.Add, null);
        using var paths = Signing(dir);
        if (write)
        {
            File.WriteAllText(paths.Output(file), "new");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }
        else Assert.Equal("old", File.ReadAllText(paths.Input(file)));
        var warning = Assert.Single(messages, m => m.Level == ModdingLogLevel.Warning);
        Assert.Contains("other", warning.Message, StringComparison.Ordinal);
        Assert.Contains("Android 7.1", warning.Message, StringComparison.Ordinal);
    }
}
