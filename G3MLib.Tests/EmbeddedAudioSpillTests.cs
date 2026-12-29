using System.Security.Cryptography;
using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.DataFile.Util;
using G3MLib.Modding.Resources;

namespace G3MLib.Tests;

public sealed class EmbeddedAudioSpillTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"G3MLibAudioSpill-{Guid.NewGuid():N}");

    public EmbeddedAudioSpillTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static byte[] Bytes(int seed, int length) => [.. Enumerable.Range(0, length).Select(i => (byte)(seed + i * 7))];

    private static readonly byte[][] Entries = [Bytes(1, AudioSpill.MinLength + 3), Bytes(2, 10), Bytes(3, 2 * 1024 * 1024 + 1)];

    private string WriteFile()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        foreach (var entry in Entries)
            data.EmbeddedAudio.Add(new GameMakerEmbeddedAudio { Data = entry });
        var path = Path.Combine(_root, "data.win");
        using (var stream = File.Create(path))
            GameMakerIO.Write(stream, data);
        return path;
    }

    private static GameMakerData Read(string path)
    {
        using var stream = File.OpenRead(path);
        return GameMakerIO.Read(stream);
    }

    private static byte[] Write(GameMakerData data)
    {
        using MemoryStream stream = new();
        GameMakerIO.Write(stream, data);
        return stream.ToArray();
    }

    [Fact]
    public void LargeEntriesWaitUntilAskedForAndThenGiveTheirBytes()
    {
        using var data = Read(WriteFile());

        Assert.True(data.EmbeddedAudio[0].IsSpilled);
        Assert.False(data.EmbeddedAudio[1].IsSpilled);
        Assert.True(data.EmbeddedAudio[2].IsSpilled);

        Assert.Equal(Entries[2], data.EmbeddedAudio[2].Data);
        Assert.False(data.EmbeddedAudio[2].IsSpilled);
        Assert.True(data.EmbeddedAudio[0].IsSpilled);
        Assert.Equal(Entries[0], data.EmbeddedAudio[0].Data);
        Assert.Equal(Entries[1], data.EmbeddedAudio[1].Data);
    }

    [Fact]
    public void HashingSoundsKeepsSpilledAudioOnTheTempDrive()
    {
        using var data = Read(WriteFile());
        data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_big"), AudioFile = data.EmbeddedAudio[0] });

        var spilled = ResourceHashService.HashAll(data);

        Assert.True(data.EmbeddedAudio[0].IsSpilled);
        data.EmbeddedAudio[0].Data = Entries[0];
        Assert.Equal(ResourceHashService.HashAll(data), spilled);
    }

    [Theory]
    [InlineData(AudioSpill.Reserve + 10, false, false)] // below the reserve plus one entry: nothing goes to the temp drive
    [InlineData(AudioSpill.Reserve + AudioSpill.MinLength + 100, true, false)] // room for the small large entry only
    public void TheSpillLeavesTheReserveFreeOnTheTempDrive(long free, bool firstSpilled, bool lastSpilled)
    {
        var path = WriteFile();
        AudioSpill.FreeSpaceForTests.Value = free;
        try
        {
            using var data = Read(path);
            Assert.Equal((firstSpilled, lastSpilled), (data.EmbeddedAudio[0].IsSpilled, data.EmbeddedAudio[2].IsSpilled));
            Assert.Equal(Entries, data.EmbeddedAudio.Select(e => e.Data));
            Assert.Equal(File.ReadAllBytes(path), Write(data));
        }
        finally
        {
            AudioSpill.FreeSpaceForTests.Value = null;
        }
    }

    [Fact]
    public void LengthAndAOnePassReadLeaveTheBytesInTheTemporaryFile()
    {
        using var data = Read(WriteFile());
        var entry = data.EmbeddedAudio[2];

        Assert.Equal(Entries[2].Length, entry.DataLength);
        Assert.Equal(Entries[2], entry.ReadDataWithoutKeeping());
        Assert.True(entry.IsSpilled);
        Assert.Equal(Entries[1].Length, data.EmbeddedAudio[1].DataLength);
    }

    [Fact]
    public void RewritingGivesTheSameBytesWithoutLoadingTheAudio()
    {
        var path = WriteFile();
        var original = File.ReadAllBytes(path);
        using var data = Read(path);

        var written = Write(data);

        Assert.Equal(original, written);
        Assert.Equal(MD5.HashData(original), MD5.HashData(written));
        Assert.True(data.EmbeddedAudio[0].IsSpilled);
        Assert.True(data.EmbeddedAudio[2].IsSpilled);
    }

    [Fact]
    public async Task SourceReplacedOrSavedOverStaysReadableAndUnchanged()
    {
        var path = WriteFile();
        var original = File.ReadAllBytes(path);
        using var data = Read(path);

        // The editor saves with a temp file moved over the original; another program may write the file in place
        var other = path + ".next";
        File.WriteAllBytes(other, Bytes(9, original.Length));
        File.Move(other, path, overwrite: true);
        File.WriteAllBytes(path, Bytes(8, 100));
        Assert.Equal(Entries[0], data.EmbeddedAudio[0].Data);

        await GameMakerIO.WriteAsync(path, data, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(Entries[2], data.EmbeddedAudio[2].Data);
    }

    [Fact]
    public void ChunkTooLargeForTheChunkBufferRoundTrips()
    {
        // Chunks over 12 MB are read straight from the stream instead of a chunk buffer
        byte[] big = Bytes(5, 13 * 1024 * 1024);
        using var source = GameMakerData.CreateNew2026LTS();
        source.EmbeddedAudio.Add(new GameMakerEmbeddedAudio { Data = big });
        source.EmbeddedAudio.Add(new GameMakerEmbeddedAudio { Data = Entries[0] });
        var original = Write(source);

        using var data = GameMakerIO.Read(new MemoryStream(original));

        Assert.True(data.EmbeddedAudio[0].IsSpilled);
        Assert.Equal(original, Write(data));
        Assert.Equal(big, data.EmbeddedAudio[0].Data);
        Assert.Equal(Entries[0], data.EmbeddedAudio[1].Data);
    }

    [Fact]
    public void ManyThreadsReadingOneEntryGetTheSameBytes()
    {
        using var data = Read(WriteFile());
        var entry = data.EmbeddedAudio[2];

        var results = new byte[16][];
        Parallel.For(0, results.Length, i => results[i] = entry.Data);

        Assert.All(results, bytes => Assert.Same(results[0], bytes));
        Assert.Equal(Entries[2], results[0]);
    }

    [Fact]
    public void SettingDataReplacesTheWaitingBytes()
    {
        using var data = Read(WriteFile());
        var entry = data.EmbeddedAudio[0];

        entry.Data = [1, 2, 3];

        Assert.False(entry.IsSpilled);
        Assert.Equal([1, 2, 3], entry.Data);
    }

    [Fact]
    public void EntryMovedOutKeepsItsBytesAfterDispose()
    {
        var data = Read(WriteFile());
        var moved = data.EmbeddedAudio[2];
        data.EmbeddedAudio.RemoveAt(2);

        data.Dispose();

        Assert.Null(data.AudioSpill);
        Assert.False(moved.IsSpilled);
        Assert.Equal(Entries[2], moved.Data);
    }
}
