using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.Modding.Patching;

namespace G3MLib.Tests;

public class BufferedWriteTests
{
    [Fact]
    public async Task FileOutputIsIdenticalToMemoryOutput()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        using var memory = new MemoryStream();
        GameMakerIO.Write(memory, data);

        var path = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}.win");
        try
        {
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write))
                await GameMakerIO.WriteAsync(file, data, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(memory.ToArray(), await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));

            await using (var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
                GameMakerIO.Write(file, data);
            Assert.Equal(memory.ToArray(), await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ABufferThatRunsOutOfMemoryIsWrittenDirectly()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        using var memory = new MemoryStream();
        GameMakerIO.Write(memory, data);
        var path = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}.win");
        try
        {
            var failed = false;
            using (var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
                GameMakerIO.Write(file, data, message =>
                {
                    // Fails once, when the whole file already sits in the buffer.
                    if (failed || !message.StartsWith("Flushing", StringComparison.Ordinal)) return;
                    failed = true;
                    throw new OutOfMemoryException();
                });
            Assert.True(failed);
            Assert.Equal(memory.ToArray(), File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ACodeEntryIsReadWhenObjectCountingFailedBeforeIt()
    {
        using var memory = new MemoryStream();
        using (var data = GameMakerData.CreateNew2026LTS())
        {
            data.Code.Add(new GameMakerCode { Name = data.Strings.MakeString("gml_Script_one") });
            GameMakerIO.Write(memory, data);
        }

        memory.Position = 0;
        var warnings = new List<string>();
        using var read = GameMakerIO.Read(memory, (warning, _) => warnings.Add(warning), message =>
        {
            if (message == "Counting objects of chunk GEN8") throw new InvalidOperationException("damaged");
        });

        Assert.Single(read.Code);
        Assert.NotEmpty(warnings);
    }

    [Fact]
    public async Task PatchOutputKeepsItsExternalAudioGroupsWithoutAnotherParse()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var original = Path.Combine(directory, "data.win");
            var modified = Path.Combine(directory, "mod.win");
            var patch = Path.Combine(directory, "p.g3mpatch");
            var output = Path.Combine(directory, "out", "data.win");
            using (var data = GameMakerData.CreateNew2026LTS())
                PatchInputService.WriteDataFile(data, original);
            using (var data = Read(original))
            {
                data.GeneralInfo.DefaultWindowWidth += 1;
                PatchInputService.WriteDataFile(data, modified, original);
            }
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken)).Success);
            using var applied = Read(output);
            using var source = Read(original);
            Assert.Equal(source.GeneralInfo.DefaultWindowWidth + 1, applied.GeneralInfo.DefaultWindowWidth);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static GameMakerData Read(string path)
    {
        using var stream = File.OpenRead(path);
        return GameMakerIO.Read(stream);
    }
}
