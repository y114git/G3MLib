using G3MLib.DataFile;
using G3MLib.Modding.Caching;

namespace G3MLib.Tests;

public sealed class G3MCacheServiceTests
{
    [Fact("G3MCacheServiceTests.cs", 14)]
    public async Task CacheRejectsChangedAndCorruptSourcesWithoutThrowing()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        var sourcePath = Path.Combine(directory, "source.win");
        var cacheDirectory = Path.Combine(directory, "cache");
        Directory.CreateDirectory(directory);
        try
        {
            G3MDataInfoSnapshot snapshot;
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                using (var stream = File.Create(sourcePath))
                {
                    GameMakerIO.Write(stream, data);
                }
                snapshot = G3MCacheService.BuildInfoSnapshot(sourcePath, data);
            }

            var options = G3MCacheOptions.FromDirectory(cacheDirectory);
            await G3MCacheService.WriteDataInfoCacheAsync(sourcePath, snapshot, options);
            Assert.NotNull(G3MCacheService.TryReadDataInfoSnapshot(sourcePath, options));

            await File.AppendAllTextAsync(sourcePath, "changed", TestContext.Current.CancellationToken);
            Assert.Null(G3MCacheService.TryReadDataInfoSnapshot(sourcePath, options));

            var cachePath = Assert.Single(Directory.GetFiles(cacheDirectory, "*.g3mcache"));
            await File.WriteAllTextAsync(cachePath, "corrupt cache", TestContext.Current.CancellationToken);
            Assert.Null(G3MCacheService.TryReadDataInfoSnapshot(sourcePath, options));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void BuildInfoSnapshotHandlesNullVariablesAndNullRoomOrder()
    {
        var sourcePath = Path.GetTempFileName();
        try
        {
            using var data = GameMakerData.CreateNew2026LTS();
            data.FORM.RemoveChunk("VARI");
            data.GeneralInfo.RoomOrder = null;

            var snapshot = G3MCacheService.BuildInfoSnapshot(sourcePath, data);

            Assert.NotNull(snapshot);
            Assert.Equal(0, snapshot.ResourceCounts["Variables"]);
            Assert.Empty(snapshot.VariablesByInstanceType);
            Assert.Empty(snapshot.RoomOrderPreview);
            Assert.Equal(0, snapshot.RoomOrderCount);
        }
        finally
        {
            File.Delete(sourcePath);
        }
    }
}
