using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.Modding.Caching;
using G3MLib.Modding.Diffing;
using G3MLib.Modding.Resources;

namespace G3MLib.Tests;

public class DiffServiceTests
{
    [Fact]
    public void UnifiedDiffKeepsMatchingLinesAfterAnInsertion()
    {
        var diff = DiffService.GenerateUnifiedDiff("a\nb\nc\nd", "a\nX\nb\nc\nd", "f.txt");
        Assert.Equal("--- a/f.txt\n+++ b/f.txt\n@@ -1,4 +1,5 @@\n a\n+X\n b\n c\n d", diff.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void UnifiedDiffSplitsDistantChangesIntoHunks()
    {
        var lines = Enumerable.Range(0, 30).Select(i => "l" + i).ToArray();
        var changed = lines.ToArray();
        changed[2] = "A";
        changed[27] = "B";
        var diff = DiffService.GenerateUnifiedDiff(string.Join('\n', lines), string.Join('\n', changed), "f.txt");
        Assert.Equal(2, diff.Split("@@ -").Length - 1);
        Assert.Contains("-l2\n+A", diff.ReplaceLineEndings("\n"));
    }

    [Fact("DiffServiceTests.cs", 10)]
    public async Task DiffSkipsBinaryAnalysisForGeneralInfoOnlyChange()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var reportPath = Path.Combine(directory, "report.md");
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                Write(originalPath, original);
            }
            using (var modified = Read(originalPath))
            {
                modified.GeneralInfo.DisplayName = modified.Strings.MakeString("changed");
                Write(modifiedPath, modified);
            }
            var result = await DiffService.CompareAsync(originalPath, modifiedPath, reportPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);
            Assert.Equal(1, result.DifferenceCount);
            Assert.DoesNotContain("## Binary Analysis", await File.ReadAllTextAsync(reportPath, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact("DiffServiceTests.cs", 42)]
    public async Task DiffReportsChangedDataFilesAndWritesReusableCache()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var reportPath = Path.Combine(directory, "report.md");
            var cachedReportPath = Path.Combine(directory, "cached-report.md");
            var cacheDirectory = Path.Combine(directory, "cache");
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                original.Rooms.Add(new GameMakerRoom
                {
                    Name = original.Strings.MakeString("room_diff")
                });
                Write(originalPath, original);
            }
            using (var modified = Read(originalPath))
            {
                modified.Rooms.ByName("room_diff").Width = 1234u;
                Write(modifiedPath, modified);
            }
            var result = await DiffService.CompareAsync(originalPath, modifiedPath, reportPath, DiffReportMode.Standard, G3MCacheOptions.FromDirectory(cacheDirectory), TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);
            Assert.True(result.DifferenceCount > 0);
            Assert.True(File.Exists(reportPath));
            Assert.NotEmpty(Directory.GetFiles(cacheDirectory));
            var cachedResult = await DiffService.CompareAsync(originalPath, modifiedPath, cachedReportPath, DiffReportMode.Standard, G3MCacheOptions.FromDirectory(cacheDirectory), TestContext.Current.CancellationToken);
            Assert.True(cachedResult.Success, cachedResult.Error);
            Assert.Equal(result.DifferenceCount, cachedResult.DifferenceCount);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static GameMakerData Read(string path)
    {
        using var stream = File.OpenRead(path);
        return GameMakerIO.Read(stream);
    }

    private static void Write(string path, GameMakerData data)
    {
        using var stream = File.Create(path);
        GameMakerIO.Write(stream, data);
    }

    [Fact]
    public async Task DiffWritesPathAwareSoundHashesAndAudioGroupFilesToSharedCache()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var dir1 = Path.Combine(directory, "v1");
            var dir2 = Path.Combine(directory, "v2");
            var cacheDir = Path.Combine(directory, "cache");
            var reportPath = Path.Combine(directory, "diff.md");
            Directory.CreateDirectory(Path.Combine(dir1, "audio"));
            Directory.CreateDirectory(Path.Combine(dir2, "audio"));

            var file1Path = Path.Combine(dir1, "data.win");
            var file2Path = Path.Combine(dir2, "data.win");
            var group1Path = Path.Combine(dir1, "audio", "custom.dat");
            var group2Path = Path.Combine(dir2, "audio", "custom.dat");

            static void WriteAudioGroup(string path, byte[] audioBytes)
            {
                using var groupData = GameMakerData.CreateNew2026LTS();
                groupData.EmbeddedAudio.Add(new GameMakerEmbeddedAudio { Data = audioBytes });
                Write(path, groupData);
            }

            WriteAudioGroup(group1Path, [10, 20, 30, 40]);
            WriteAudioGroup(group2Path, [99, 88, 77, 66]);

            string expectedPathAwareSoundHash;
            using (var d1 = GameMakerData.CreateNew2026LTS())
            {
                while (d1.AudioGroups.Count == 0)
                    d1.AudioGroups.Add(new GameMakerAudioGroup { Name = d1.Strings.MakeString("audiogroup_default") });
                var customGroup = new GameMakerAudioGroup
                {
                    Name = d1.Strings.MakeString("ag_custom"),
                    Path = d1.Strings.MakeString("audio/custom.dat")
                };
                d1.AudioGroups.Add(customGroup);
                d1.Sounds.Add(new GameMakerSound
                {
                    Name = d1.Strings.MakeString("snd_external"),
                    Type = d1.Strings.MakeString(".ogg"),
                    GroupID = 1,
                    AudioGroup = customGroup,
                    AudioID = 0
                });
                Write(file1Path, d1);
                expectedPathAwareSoundHash = ResourceHashService.HashAll(d1, file1Path)["Sounds"]["snd_external"];
                Assert.NotEqual(ResourceHashService.HashAll(d1)["Sounds"]["snd_external"], expectedPathAwareSoundHash);
            }

            using (var d2 = Read(file1Path))
            {
                d2.GeneralInfo.LastObj++;
                Write(file2Path, d2);
            }

            var cacheOptions = G3MCacheOptions.FromDirectory(cacheDir);
            var diff = await DiffService.CompareAsync(file1Path, file2Path, reportPath, DiffReportMode.Standard, cacheOptions, TestContext.Current.CancellationToken);
            Assert.True(diff.Success, diff.Error);
            Assert.NotNull(diff.ByType);
            Assert.True(diff.ByType.TryGetValue("Sounds", out var soundDiff) && soundDiff.Changed == 1);

            var cached1 = G3MCacheService.TryReadDataCache(file1Path, cacheOptions);
            Assert.NotNull(cached1);
            Assert.Equal(expectedPathAwareSoundHash, cached1.ResourceHashes["Sounds"]["snd_external"]);

            WriteAudioGroup(group1Path, [1, 2, 3, 4, 5]);
            Assert.Null(G3MCacheService.TryReadDataCache(file1Path, cacheOptions));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
