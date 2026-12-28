using System.Collections;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using G3MLib.Analyzer;
using G3MLib.Analyzer.Decompiler;
using G3MLib.DataFile.Decompiler;
using G3MLib.Modding.Hashing;
using G3MLib.Modding.Resources;
using G3MLib.DataFile;
using G3MLib.DataFile.Compiler;
using G3MLib.DataFile.Models;
using G3MLib.DataFile.Util;
using G3MLib.Modding.Diffing;
using G3MLib.Modding.Logging;
using G3MLib.Modding.Merging;
using G3MLib.Modding.Patching;
using G3MLib.Modding.XDelta;

namespace G3MLib.Tests;

public class PatchServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PatchManifestsRecordLibraryVersionAndAcceptLegacyInputs(bool sequential)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var original = Path.Combine(directory, "original.win");
            var modified = Path.Combine(directory, "modified.win");
            var patch = Path.Combine(directory, "change.g3mpatch");
            var merged = Path.Combine(directory, "merged.g3mpatch");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                Write(original, data);
                data.Rooms[0].Width++;
                Write(modified, data);
            }
            var created = await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            using (var archive = System.IO.Compression.ZipFile.Open(patch, System.IO.Compression.ZipArchiveMode.Update))
            {
                var entry = archive.GetEntry("g3mpatch.json");
                System.Text.Json.Nodes.JsonObject manifest;
                using (var stream = entry.Open())
                    manifest = System.Text.Json.Nodes.JsonNode.Parse(stream).AsObject();
                Assert.Equal("G3MLib", manifest["library"]["name"].GetValue<string>());
                Assert.Equal(Modding.ModdingMetadata.LibraryVersion, manifest["library"]["version"].GetValue<string>());
                manifest.Remove("library");
                Assert.Null(System.Text.Json.JsonSerializer.Deserialize<G3MPatchManifest>(manifest.ToJsonString()).Library);
                entry.Delete();
                using var output = archive.CreateEntry("g3mpatch.json").Open();
                System.Text.Json.JsonSerializer.Serialize(output, manifest);
            }
            var applied = await PatchService.ApplyPatchAsync(original, patch, Path.Combine(directory, "applied.win"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            var result = await MergeService.MergePatchesAsync(original, [patch, patch], new MergeOptions
            {
                OutputPath = merged,
                UseSequentialMerge = sequential
            }, TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);
            using var mergedArchive = System.IO.Compression.ZipFile.OpenRead(merged);
            using var manifestStream = mergedArchive.GetEntry("g3mpatch.json").Open();
            var mergedManifest = System.Text.Json.JsonSerializer.Deserialize<G3MPatchManifest>(manifestStream);
            Assert.Equal("G3MLib", mergedManifest.Library.Name);
            Assert.Equal(Modding.ModdingMetadata.LibraryVersion, mergedManifest.Library.Version);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialMergeRejectsPropertyMerging()
    {
        var result = await MergeService.MergePatchesAsync("unused.win", [], new MergeOptions { UseSequentialMerge = true, UsePropertyMerge = true }, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal("Sequential merge does not support code or property merging.", result.Error);
    }

    [Fact]
    public async Task MergeDataInputsSupportsOverlayWithoutManifest()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var original = Path.Combine(directory, "original.win");
            var modified = Path.Combine(directory, "modified.win");
            var output = Path.Combine(directory, "merged.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                Write(original, data);
                data.GeneralInfo.LastObj = 321;
                Write(modified, data);
            }

            var result = await MergeService.MergePatchesAsync(original, [modified, modified], new MergeOptions { ApplyPath = output }, TestContext.Current.CancellationToken);

            Assert.True(result.Success, result.Error);
            using var merged = Read(output);
            Assert.Equal(321u, merged.GeneralInfo.LastObj);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task InvalidPatchPreservesExistingOutputAndOriginal()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var original = Path.Combine(directory, "original.win");
            var patch = Path.Combine(directory, "invalid.g3mpatch");
            using (var data = GameMakerData.CreateNew2026LTS())
                Write(original, data);
            var expected = await File.ReadAllBytesAsync(original, TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(patch, "invalid zip", TestContext.Current.CancellationToken);

            var result = await PatchService.ApplyPatchAsync(original, patch, original, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.True(File.Exists(original));
            Assert.Equal(expected, await File.ReadAllBytesAsync(original, TestContext.Current.CancellationToken));
            Assert.Equal(2, Directory.GetFiles(directory).Length);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory("PatchServiceTests.cs", 9)]
    [InlineData([false])]
    [InlineData([true])]
    public async Task PatchRoundTripFindsNamedResourceAfterIndexShift(bool includesRoomOrder)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "change.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");
            var reportPath = Path.Combine(directory, "round-trip.md");
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                original.Rooms.Add(new GameMakerRoom
                {
                    Name = original.Strings.MakeString("room_target")
                });
                Write(originalPath, original);
            }
            using (var modified = Read(originalPath))
            {
                modified.Rooms.Insert(0, new GameMakerRoom
                {
                    Name = modified.Strings.MakeString("room_inserted")
                });
                modified.Rooms.ByName("room_target").Width = 1234u;
                if (includesRoomOrder)
                {
                    ((Collection<GameMakerResourceById<GameMakerRoom, GameMakerChunkROOM>>)(object)modified.GeneralInfo.RoomOrder).Add(new GameMakerResourceById<GameMakerRoom, GameMakerChunkROOM>
                    {
                        Resource = modified.Rooms.ByName("room_inserted")
                    });
                    ((Collection<GameMakerResourceById<GameMakerRoom, GameMakerChunkROOM>>)(object)modified.GeneralInfo.RoomOrder).Add(new GameMakerResourceById<GameMakerRoom, GameMakerChunkROOM>
                    {
                        Resource = modified.Rooms.ByName("room_target")
                    });
                }
                Write(modifiedPath, modified);
            }
            Assert.True((await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.ValidatePatchAsync(patchPath, originalPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var diff = await DiffService.CompareAsync(outputPath, modifiedPath, reportPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(diff.Success, diff.Error);
            var condition = diff.DifferenceCount == 0;
            Assert.True(condition, await File.ReadAllTextAsync(reportPath, TestContext.Current.CancellationToken));
            using var output = Read(outputPath);
            Assert.Equal(1234u, output.Rooms.ByName("room_target").Width);
            Assert.NotNull(output.Rooms.ByName("room_inserted"));
            IEnumerable<string> expected;
            if (!includesRoomOrder)
            {
                IEnumerable<string> enumerable = [];
                expected = enumerable;
            }
            else
            {
                IEnumerable<string> enumerable = ["room_inserted", "room_target"];
                expected = enumerable;
            }
            Assert.Equal(expected, output.GeneralInfo.RoomOrder.Select(room => room.Resource?.Name?.Content ?? string.Empty));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact("PatchServiceTests.cs", 69)]
    public async Task MergeAppliesIndependentRoomChanges()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var firstPath = Path.Combine(directory, "first.win");
            var secondPath = Path.Combine(directory, "second.win");
            var firstPatch = Path.Combine(directory, "first.g3mpatch");
            var secondPatch = Path.Combine(directory, "second.g3mpatch");
            var outputPath = Path.Combine(directory, "merged.win");
            var expectedPath = Path.Combine(directory, "expected.win");
            var reportPath = Path.Combine(directory, "merge.md");
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                original.Rooms.Add(new GameMakerRoom
                {
                    Name = original.Strings.MakeString("room_first")
                });
                original.Rooms.Add(new GameMakerRoom
                {
                    Name = original.Strings.MakeString("room_second")
                });
                Write(originalPath, original);
            }
            using (var first = Read(originalPath))
            {
                first.Rooms.ByName("room_first").Width = 111u;
                Write(firstPath, first);
            }
            using (var second = Read(originalPath))
            {
                second.Rooms.ByName("room_second").Height = 222u;
                Write(secondPath, second);
            }
            using (var expected = Read(originalPath))
            {
                expected.Rooms.ByName("room_first").Width = 111u;
                expected.Rooms.ByName("room_second").Height = 222u;
                Write(expectedPath, expected);
            }
            Assert.True((await PatchService.CreatePatchAsync(originalPath, firstPath, firstPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.CreatePatchAsync(originalPath, secondPath, secondPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await MergeService.MergePatchesAsync(originalPath, [firstPatch, secondPatch], new MergeOptions
            {
                ApplyPath = outputPath
            }, TestContext.Current.CancellationToken)).Success);
            var diff = await DiffService.CompareAsync(outputPath, expectedPath, reportPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(diff.Success, diff.Error);
            var condition = diff.DifferenceCount == 0;
            Assert.True(condition, await File.ReadAllTextAsync(reportPath, TestContext.Current.CancellationToken));
            using var output = Read(outputPath);
            Assert.Equal(111u, output.Rooms.ByName("room_first").Width);
            Assert.Equal(222u, output.Rooms.ByName("room_second").Height);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact("PatchServiceTests.cs", 126)]
    public async Task SequentialMergeKeepsChangesWhenBothPatchesShiftIndices()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var firstPath = Path.Combine(directory, "first.win");
            var secondPath = Path.Combine(directory, "second.win");
            var firstPatch = Path.Combine(directory, "first.g3mpatch");
            var secondPatch = Path.Combine(directory, "second.g3mpatch");
            Path.Combine(directory, "first-applied.win");
            var outputPath = Path.Combine(directory, "merged.win");
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                string[] array = ["room_a", "room_b", "room_c"];
                foreach (var name in array)
                {
                    original.Rooms.Add(new GameMakerRoom
                    {
                        Name = original.Strings.MakeString(name)
                    });
                }
                Write(originalPath, original);
            }
            using (var first = Read(originalPath))
            {
                first.Rooms.Insert(0, new GameMakerRoom
                {
                    Name = first.Strings.MakeString("room_first_inserted")
                });
                first.Rooms.ByName("room_a").Width = 101u;
                Write(firstPath, first);
            }
            using (var second = Read(originalPath))
            {
                second.Rooms.Insert(0, new GameMakerRoom
                {
                    Name = second.Strings.MakeString("room_second_inserted")
                });
                second.Rooms.ByName("room_c").Height = 303u;
                Write(secondPath, second);
            }
            Assert.True((await PatchService.CreatePatchAsync(originalPath, firstPath, firstPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.CreatePatchAsync(originalPath, secondPath, secondPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await MergeService.MergePatchesAsync(originalPath, [firstPatch, secondPatch], new MergeOptions
            {
                ApplyPath = outputPath,
                UseSequentialMerge = true
            }, TestContext.Current.CancellationToken)).Success);
            using var output = Read(outputPath);
            Assert.Equal(101u, output.Rooms.ByName("room_a").Width);
            Assert.Equal(303u, output.Rooms.ByName("room_c").Height);
            Assert.NotNull(output.Rooms.ByName("room_first_inserted"));
            Assert.NotNull(output.Rooms.ByName("room_second_inserted"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact("PatchServiceTests.cs", 177)]
    public async Task MergeKeepsIndependentChangesAfterMultipleResourceIndexShifts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var firstPath = Path.Combine(directory, "first.win");
            var secondPath = Path.Combine(directory, "second.win");
            var firstPatch = Path.Combine(directory, "first.g3mpatch");
            var secondPatch = Path.Combine(directory, "second.g3mpatch");
            var outputPath = Path.Combine(directory, "merged.win");
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                string[] array = ["room_a", "room_b", "room_c", "room_d", "room_e", "room_f", "room_g"];
                foreach (var name in array)
                {
                    original.Rooms.Add(new GameMakerRoom
                    {
                        Name = original.Strings.MakeString(name)
                    });
                }
                Write(originalPath, original);
            }
            using (var first = Read(originalPath))
            {
                first.Rooms.Insert(0, new GameMakerRoom
                {
                    Name = first.Strings.MakeString("room_first_0")
                });
                first.Rooms.Insert(1, new GameMakerRoom
                {
                    Name = first.Strings.MakeString("room_first_1")
                });
                first.Rooms.Remove(first.Rooms.ByName("room_f"));
                first.Rooms.ByName("room_c").Width = 123u;
                Write(firstPath, first);
            }
            using (var second = Read(originalPath))
            {
                second.Rooms.Insert(2, new GameMakerRoom
                {
                    Name = second.Strings.MakeString("room_second")
                });
                second.Rooms.Remove(second.Rooms.ByName("room_b"));
                second.Rooms.ByName("room_g").Height = 456u;
                Write(secondPath, second);
            }
            Assert.True((await PatchService.CreatePatchAsync(originalPath, firstPath, firstPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.CreatePatchAsync(originalPath, secondPath, secondPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await MergeService.MergePatchesAsync(originalPath, [firstPatch, secondPatch], new MergeOptions
            {
                ApplyPath = outputPath
            }, TestContext.Current.CancellationToken)).Success);
            using var output = Read(outputPath);
            Assert.Equal(123u, output.Rooms.ByName("room_c").Width);
            Assert.Equal(456u, output.Rooms.ByName("room_g").Height);
            Assert.NotNull(output.Rooms.ByName("room_first_0"));
            Assert.NotNull(output.Rooms.ByName("room_first_1"));
            Assert.NotNull(output.Rooms.ByName("room_second"));
            Assert.Null(output.Rooms.ByName("room_b"));
            Assert.Null(output.Rooms.ByName("room_f"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact("PatchServiceTests.cs", 233)]
    public async Task MergePreservesGameObjectReferencesAfterIndexShifts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var firstPath = Path.Combine(directory, "first.win");
            var secondPath = Path.Combine(directory, "second.win");
            var firstPatch = Path.Combine(directory, "first.g3mpatch");
            var secondPatch = Path.Combine(directory, "second.g3mpatch");
            var firstAppliedPath = Path.Combine(directory, "first-applied.win");
            var outputPath = Path.Combine(directory, "merged.win");
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                GameMakerGameObject parent = new()
                {
                    Name = original.Strings.MakeString("obj_parent")
                };
                original.GameObjects.Add(parent);
                original.GameObjects.Add(new GameMakerGameObject
                {
                    Name = original.Strings.MakeString("obj_child"),
                    ParentId = parent
                });
                original.GameObjects.Add(new GameMakerGameObject
                {
                    Name = original.Strings.MakeString("obj_target")
                });
                Write(originalPath, original);
            }
            using (var first = Read(originalPath))
            {
                first.GameObjects.Insert(0, new GameMakerGameObject
                {
                    Name = first.Strings.MakeString("obj_first")
                });
                first.GameObjects.ByName("obj_child").Depth = 321;
                Write(firstPath, first);
            }
            using (var second = Read(originalPath))
            {
                second.GameObjects.Insert(1, new GameMakerGameObject
                {
                    Name = second.Strings.MakeString("obj_second")
                });
                second.GameObjects.ByName("obj_child").Solid = true;
                second.GameObjects.ByName("obj_target").Solid = true;
                Write(secondPath, second);
            }
            Assert.True((await PatchService.CreatePatchAsync(originalPath, firstPath, firstPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.CreatePatchAsync(originalPath, secondPath, secondPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.ApplyPatchAsync(originalPath, firstPatch, firstAppliedPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
            using (var firstApplied = Read(firstAppliedPath))
            {
                Assert.Equal(321, firstApplied.GameObjects.ByName("obj_child").Depth);
            }
            Assert.True((await MergeService.MergePatchesAsync(originalPath, [firstPatch, secondPatch], new MergeOptions
            {
                ApplyPath = outputPath
            }, TestContext.Current.CancellationToken)).Success);
            using var output = Read(outputPath);
            Assert.Equal(321, output.GameObjects.ByName("obj_child").Depth);
            Assert.True(output.GameObjects.ByName("obj_child").Solid);
            Assert.True(output.GameObjects.ByName("obj_target").Solid);
            var parentResource = output.GameObjects.ByName("obj_child").ParentId;
            Assert.NotNull(parentResource);
            Assert.Equal("obj_parent", parentResource.Name.Content);
            Assert.NotNull(output.GameObjects.ByName("obj_first"));
            Assert.NotNull(output.GameObjects.ByName("obj_second"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact("PatchServiceTests.cs", 296)]
    public async Task MergeCombinesThreePatchesWithIndependentRoomIndexShifts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var firstPath = Path.Combine(directory, "first.win");
            var secondPath = Path.Combine(directory, "second.win");
            var thirdPath = Path.Combine(directory, "third.win");
            var firstPatch = Path.Combine(directory, "first.g3mpatch");
            var secondPatch = Path.Combine(directory, "second.g3mpatch");
            var thirdPatch = Path.Combine(directory, "third.g3mpatch");
            var outputPath = Path.Combine(directory, "merged.win");
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                string[] array = ["room_a", "room_b", "room_c", "room_d", "room_e", "room_f"];
                foreach (var name in array)
                {
                    original.Rooms.Add(new GameMakerRoom
                    {
                        Name = original.Strings.MakeString(name)
                    });
                }
                Write(originalPath, original);
            }
            using (var first = Read(originalPath))
            {
                first.Rooms.Insert(0, new GameMakerRoom
                {
                    Name = first.Strings.MakeString("room_first")
                });
                first.Rooms.ByName("room_a").Width = 101u;
                first.GeneralInfo.LastObj = 101u;
                Write(firstPath, first);
            }
            using (var second = Read(originalPath))
            {
                second.Rooms.Insert(3, new GameMakerRoom
                {
                    Name = second.Strings.MakeString("room_second")
                });
                second.Rooms.Remove(second.Rooms.ByName("room_b"));
                second.Rooms.ByName("room_c").Height = 202u;
                second.GeneralInfo.DefaultWindowWidth = 202u;
                Write(secondPath, second);
            }
            using (var third = Read(originalPath))
            {
                third.Rooms.Insert(1, new GameMakerRoom
                {
                    Name = third.Strings.MakeString("room_third")
                });
                third.Rooms.Remove(third.Rooms.ByName("room_d"));
                third.Rooms.ByName("room_e").Width = 303u;
                third.GeneralInfo.DefaultWindowHeight = 303u;
                Write(thirdPath, third);
            }
            Assert.True((await PatchService.CreatePatchAsync(originalPath, firstPath, firstPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.CreatePatchAsync(originalPath, secondPath, secondPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.CreatePatchAsync(originalPath, thirdPath, thirdPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await MergeService.MergePatchesAsync(originalPath, [firstPatch, secondPatch, thirdPatch], new MergeOptions
            {
                ApplyPath = outputPath,
                UsePropertyMerge = true
            }, TestContext.Current.CancellationToken)).Success);
            Assert.NotEmpty(Directory.GetFiles(directory, "*.merge_log.md"));
            using var output = Read(outputPath);
            Assert.Equal(101u, output.Rooms.ByName("room_a").Width);
            Assert.Equal(202u, output.Rooms.ByName("room_c").Height);
            Assert.Equal(303u, output.Rooms.ByName("room_e").Width);
            Assert.Equal(101u, output.GeneralInfo.LastObj);
            Assert.Equal(202u, output.GeneralInfo.DefaultWindowWidth);
            Assert.Equal(303u, output.GeneralInfo.DefaultWindowHeight);
            Assert.NotNull(output.Rooms.ByName("room_first"));
            Assert.NotNull(output.Rooms.ByName("room_second"));
            Assert.NotNull(output.Rooms.ByName("room_third"));
            Assert.Null(output.Rooms.ByName("room_b"));
            Assert.Null(output.Rooms.ByName("room_d"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact("PatchServiceTests.cs", 368)]
    public async Task MergeKeepsHighIndexRoomsAcrossThreeShiftedPatches()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            string[] paths =
            [
                Path.Combine(directory, "first.win"),
                Path.Combine(directory, "second.win"),
                Path.Combine(directory, "third.win")
            ];
            string[] patches =
            [
                Path.Combine(directory, "first.g3mpatch"),
                Path.Combine(directory, "second.g3mpatch"),
                Path.Combine(directory, "third.g3mpatch")
            ];
            var outputPath = Path.Combine(directory, "merged.win");
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                for (var i = 0; i < 130; i++)
                {
                    original.Rooms.Add(new GameMakerRoom
                    {
                        Name = original.Strings.MakeString($"room_{i:D3}")
                    });
                }
                Write(originalPath, original);
            }
            using (var first = Read(originalPath))
            {
                first.Rooms.Insert(0, new GameMakerRoom
                {
                    Name = first.Strings.MakeString("room_first")
                });
                first.Rooms.Remove(first.Rooms.ByName("room_010"));
                first.Rooms.ByName("room_123").Width = 1123u;
                Write(paths[0], first);
            }
            using (var second = Read(originalPath))
            {
                second.Rooms.Insert(119, new GameMakerRoom
                {
                    Name = second.Strings.MakeString("room_second")
                });
                second.Rooms.Remove(second.Rooms.ByName("room_020"));
                second.Rooms.ByName("room_124").Height = 2124u;
                Write(paths[1], second);
            }
            using (var third = Read(originalPath))
            {
                third.Rooms.Insert(125, new GameMakerRoom
                {
                    Name = third.Strings.MakeString("room_third")
                });
                third.Rooms.Remove(third.Rooms.ByName("room_030"));
                third.Rooms.ByName("room_125").Width = 3125u;
                Write(paths[2], third);
            }
            for (var j = 0; j < patches.Length; j++)
            {
                Assert.True((await PatchService.CreatePatchAsync(originalPath, paths[j], patches[j], cancellationToken: TestContext.Current.CancellationToken)).Success);
            }
            Assert.True((await MergeService.MergePatchesAsync(originalPath, [.. patches], new MergeOptions
            {
                ApplyPath = outputPath
            }, TestContext.Current.CancellationToken)).Success);
            using var output = Read(outputPath);
            Assert.Equal(1123u, output.Rooms.ByName("room_123").Width);
            Assert.Equal(2124u, output.Rooms.ByName("room_124").Height);
            Assert.Equal(3125u, output.Rooms.ByName("room_125").Width);
            Assert.NotNull(output.Rooms.ByName("room_first"));
            Assert.NotNull(output.Rooms.ByName("room_second"));
            Assert.NotNull(output.Rooms.ByName("room_third"));
            Assert.Null(output.Rooms.ByName("room_010"));
            Assert.Null(output.Rooms.ByName("room_020"));
            Assert.Null(output.Rooms.ByName("room_030"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact("PatchServiceTests.cs", 440)]
    public async Task MergeKeepsSixIndependentHighIndexChangesAfterDivergentRoomShifts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            List<string> patchPaths = [];
            int[] insertionIndexes = [0, 24, 48, 72, 96, 120];
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                for (var i = 0; i < 140; i++)
                {
                    original.Rooms.Add(new GameMakerRoom
                    {
                        Name = original.Strings.MakeString($"room_{i:D3}")
                    });
                }
                Write(originalPath, original);
            }
            for (var j = 0; j < insertionIndexes.Length; j++)
            {
                var modifiedPath = Path.Combine(directory, $"mod_{j}.win");
                var patchPath = Path.Combine(directory, $"mod_{j}.g3mpatch");
                using (var modified = Read(originalPath))
                {
                    modified.Rooms.Insert(insertionIndexes[j], new GameMakerRoom
                    {
                        Name = modified.Strings.MakeString($"mod_room_{j}")
                    });
                    modified.Rooms.Remove(modified.Rooms.ByName($"room_{j + 10:D3}"));
                    modified.Rooms.ByName($"room_{120 + j:D3}").Width = (uint)(5000 + j);
                    Write(modifiedPath, modified);
                }
                Assert.True((await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
                patchPaths.Add(patchPath);
            }
            var outputPath = Path.Combine(directory, "merged.win");
            Assert.True((await MergeService.MergePatchesAsync(originalPath, patchPaths, new MergeOptions
            {
                ApplyPath = outputPath,
                UsePropertyMerge = true
            }, TestContext.Current.CancellationToken)).Success);
            using var output = Read(outputPath);
            for (var k = 0; k < insertionIndexes.Length; k++)
            {
                Assert.NotNull(output.Rooms.ByName($"mod_room_{k}"));
                Assert.Null(output.Rooms.ByName($"room_{k + 10:D3}"));
                Assert.Equal((uint)(5000 + k), output.Rooms.ByName($"room_{120 + k:D3}").Width);
            }
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static GameMakerData Read(string source)
    {
        using var stream = File.OpenRead(source);
        return GameMakerIO.Read(stream);
    }

    private static byte[] ToBytes(GameMakerData data)
    {
        using var stream = new MemoryStream();
        GameMakerIO.Write(stream, data);
        return stream.ToArray();
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    [Fact]
    public async Task ApplyPatchInMemoryMatchesModifiedDataBytesAndChunkDigests()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "change.g3mpatch");

            using (var v1 = GameMakerData.CreateNew2026LTS())
            {
                v1.Rooms.Add(new GameMakerRoom
                {
                    Name = v1.Strings.MakeString("room_alpha"),
                    Width = 640,
                    Height = 480
                });
                v1.GameObjects.Add(new GameMakerGameObject
                {
                    Name = v1.Strings.MakeString("obj_hero"),
                    Depth = 10
                });
                Write(originalPath, v1);
            }

            byte[] expectedBytes;
            using (var v2 = Read(originalPath))
            {
                v2.Rooms.Insert(0, new GameMakerRoom
                {
                    Name = v2.Strings.MakeString("room_intro"),
                    Width = 800,
                    Height = 600
                });
                v2.Rooms.ByName("room_alpha").Width = 1280;
                v2.GameObjects.ByName("obj_hero").Depth = -50;
                v2.GameObjects.ByName("obj_hero").Solid = true;
                v2.GeneralInfo.LastObj = 777;
                Write(modifiedPath, v2);
                expectedBytes = ToBytes(v2);
            }

            var created = await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);

            List<BatchProgress> progressUpdates = [];
            using var inMemoryCopy = Read(originalPath);
            var applyResult = await PatchService.ApplyPatchAsync(
                inMemoryCopy,
                patchPath,
                new PatchApplyOptions { ValidateBeforeApply = true },
                new SynchronousProgress<BatchProgress>(progressUpdates.Add),
                TestContext.Current.CancellationToken);

            Assert.True(applyResult.Success, applyResult.Error);
            Assert.True(applyResult.AppliedCount > 0);
            Assert.Equal(0, applyResult.FailedCount);
            Assert.Empty(applyResult.Warnings);
            Assert.NotEmpty(progressUpdates);
            Assert.Equal(progressUpdates[^1].Total, progressUpdates[^1].Done);

            var actualBytes = ToBytes(inMemoryCopy);
            Assert.Empty(ChunkDigests.Compare(ChunkDigests.Compute(new MemoryStream(actualBytes), token: TestContext.Current.CancellationToken), ChunkDigests.Compute(new MemoryStream(expectedBytes), token: TestContext.Current.CancellationToken)));
            Assert.Equal(expectedBytes, actualBytes);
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
    public async Task ApplyPatchInMemoryAndFileVersionProduceIdenticalResults()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "change.g3mpatch");
            var fileAppliedPath = Path.Combine(directory, "file-applied.win");

            using (var v1 = GameMakerData.CreateNew2026LTS())
            {
                v1.Rooms.Add(new GameMakerRoom
                {
                    Name = v1.Strings.MakeString("room_one"),
                    Width = 320,
                    Height = 240
                });
                v1.Rooms.Add(new GameMakerRoom
                {
                    Name = v1.Strings.MakeString("room_two"),
                    Width = 640,
                    Height = 360
                });
                Write(originalPath, v1);
            }

            using (var v2 = Read(originalPath))
            {
                v2.Rooms.Insert(0, new GameMakerRoom
                {
                    Name = v2.Strings.MakeString("room_zero"),
                    Width = 1024,
                    Height = 768
                });
                v2.Rooms.ByName("room_two").Height = 900;
                v2.GeneralInfo.DefaultWindowWidth = 1600;
                Write(modifiedPath, v2);
            }

            Assert.True((await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);

            var fileResult = await PatchService.ApplyPatchAsync(originalPath, patchPath, fileAppliedPath, cancellationToken: TestContext.Current.CancellationToken);
            using var inMemoryData = Read(originalPath);
            var inMemoryResult = await PatchService.ApplyPatchAsync(inMemoryData, patchPath, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(fileResult.Success, inMemoryResult.Success);
            Assert.Equal(fileResult.Error, inMemoryResult.Error);
            Assert.Equal(fileResult.AppliedCount, inMemoryResult.AppliedCount);
            Assert.Equal(fileResult.FailedCount, inMemoryResult.FailedCount);
            Assert.Equal(fileResult.Warnings, inMemoryResult.Warnings);

            var fileBytes = await File.ReadAllBytesAsync(fileAppliedPath, TestContext.Current.CancellationToken);
            var memoryBytes = ToBytes(inMemoryData);
            Assert.Empty(ChunkDigests.Compare(ChunkDigests.Compute(new MemoryStream(fileBytes), token: TestContext.Current.CancellationToken), ChunkDigests.Compute(new MemoryStream(memoryBytes), token: TestContext.Current.CancellationToken)));
            Assert.Equal(fileBytes, memoryBytes);

            var minimalModifiedPath = Path.Combine(directory, "minimal-modified.win");
            var minimalPatchPath = Path.Combine(directory, "minimal.g3mpatch");
            var minimalFileOutPath = Path.Combine(directory, "minimal-out.win");
            using (var v2Minimal = Read(originalPath))
            {
                v2Minimal.GeneralInfo.LastObj = 999;
                Write(minimalModifiedPath, v2Minimal);
            }

            Assert.True((await PatchService.CreatePatchAsync(originalPath, minimalModifiedPath, minimalPatchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);

            var minimalFileResult = await PatchService.ApplyPatchAsync(originalPath, minimalPatchPath, minimalFileOutPath, cancellationToken: TestContext.Current.CancellationToken);
            using var minimalMemoryData = Read(originalPath);
            using var patchStream = new MemoryStream(await File.ReadAllBytesAsync(minimalPatchPath, TestContext.Current.CancellationToken));
            var minimalStreamResult = await PatchService.ApplyPatchAsync(minimalMemoryData, patchStream, cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(patchStream.CanRead);
            Assert.Equal(minimalFileResult.Success, minimalStreamResult.Success);
            Assert.Equal(minimalFileResult.AppliedCount, minimalStreamResult.AppliedCount);
            Assert.Equal(minimalFileResult.FailedCount, minimalStreamResult.FailedCount);
            Assert.Equal(await File.ReadAllBytesAsync(minimalFileOutPath, TestContext.Current.CancellationToken), ToBytes(minimalMemoryData));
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
    public async Task ApplyPatchInMemoryFromZipEntryStreamWorksWithoutTempFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "data.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "mod.g3mpatch");
            var modZipPath = Path.Combine(directory, "package.zip");

            using (var original = GameMakerData.CreateNew2026LTS())
            {
                Write(originalPath, original);
                original.Rooms[0].Width = 1920;
                Write(modifiedPath, original);
            }

            Assert.True((await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);

            using (var zipStream = File.Create(modZipPath))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(patchPath, "patches/mod.g3mpatch");
            }

            using var modZip = ZipFile.OpenRead(modZipPath);
            using var data = Read(originalPath);
            using var entryStream = modZip.GetEntry("patches/mod.g3mpatch")!.Open();
            var applyResult = await PatchService.ApplyPatchAsync(data, entryStream, null, cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(applyResult.Success, applyResult.Error);
            Assert.Equal(1920u, data.Rooms[0].Width);
            Assert.Equal(await File.ReadAllBytesAsync(modifiedPath, TestContext.Current.CancellationToken), ToBytes(data));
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
    public async Task ApplyPatchInMemoryValidateBeforeApplyRejectsBadPatchWithoutMutatingData()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        data.Rooms[0].Width = 777;
        var beforeBytes = ToBytes(data);
        var beforeDigests = ChunkDigests.Compute(new MemoryStream(beforeBytes), token: TestContext.Current.CancellationToken);

        using (var missingManifestStream = new MemoryStream())
        {
            using (var archive = new ZipArchive(missingManifestStream, ZipArchiveMode.Create, leaveOpen: true))
            using (var writer = new StreamWriter(archive.CreateEntry("Rooms/room0/room.json").Open(), Encoding.UTF8))
            {
                writer.Write("{}");
            }
            missingManifestStream.Position = 0;

            var result1 = await PatchService.ApplyPatchAsync(data, missingManifestStream, new PatchApplyOptions { ValidateBeforeApply = true }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result1.Success);
            Assert.Contains("g3mpatch.json", result1.Error, StringComparison.OrdinalIgnoreCase);
        }

        using (var corruptJsonStream = new MemoryStream())
        {
            using (var archive = new ZipArchive(corruptJsonStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var manifestWriter = new StreamWriter(archive.CreateEntry("g3mpatch.json").Open(), Encoding.UTF8))
                {
                    manifestWriter.Write("""{"patchVersion":1}""");
                }
                using (var roomWriter = new StreamWriter(archive.CreateEntry("Rooms/room0/room.json").Open(), Encoding.UTF8))
                {
                    roomWriter.Write("{not-valid-json");
                }
            }
            corruptJsonStream.Position = 0;

            var result2 = await PatchService.ApplyPatchAsync(data, corruptJsonStream, new PatchApplyOptions { ValidateBeforeApply = true }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result2.Success);
            Assert.Contains("Invalid patch JSON", result2.Error, StringComparison.OrdinalIgnoreCase);
        }

        var afterBytes = ToBytes(data);
        Assert.Empty(ChunkDigests.Compare(beforeDigests, ChunkDigests.Compute(new MemoryStream(afterBytes), token: TestContext.Current.CancellationToken)));
        Assert.Equal(beforeBytes, afterBytes);
    }

    [Theory]
    [InlineData("{not-json")]
    [InlineData("null")]
    public async Task ApplyPatchWithMalformedManifestReturnsErrorNamingThePatchPath(string manifest)
    {
        var patchPath = Path.Combine(Path.GetTempPath(), $"g3mlib_badmanifest_{Guid.NewGuid():N}.g3mpatch");
        try
        {
            using (var archive = ZipFile.Open(patchPath, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("g3mpatch.json").Open(), Encoding.UTF8))
            {
                writer.Write(manifest);
            }

            using var data = GameMakerData.CreateNew2026LTS();
            var result = await PatchService.ApplyPatchAsync(data, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result.Success);
            Assert.Contains(patchPath, result.Error, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(patchPath);
        }
    }

    private sealed class MockOversizedSeekableStream(long length) : MemoryStream
    {
        public override long Length => length;
    }

    [Fact]
    public void PatchFileSystemLoadFromZipThrowsWhenStreamExceedsMaxPayloadBytes()
    {
        using var stream = new MockOversizedSeekableStream(PatchFileSystem.MaxPayloadBytes + 1024);
        var ex = Assert.Throws<InvalidDataException>(() => PatchFileSystem.LoadFromZip(stream));
        Assert.Contains("maximum allowed size", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("EmbeddedTextures/../../escape.png")]
    [InlineData("EmbeddedTextures/C:/escape.png")]
    [InlineData("/rooted/escape.png")]
    [InlineData("EmbeddedTextures\\..\\escape.png")]
    public void PatchArchiveWithAnUnsafeEntryNameIsRefused(string entryName)
    {
        using MemoryStream stream = new();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(archive.CreateEntry(entryName).Open(), Encoding.UTF8);
            writer.Write("x");
        }

        stream.Position = 0;
        var error = Assert.Throws<InvalidDataException>(() => PatchFileSystem.LoadFromZip(stream));
        Assert.Contains("unsafe name", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PatchArchiveWithAnOversizedManifestIsRefused()
    {
        using MemoryStream stream = new();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entryStream = archive.CreateEntry("g3mpatch.json", CompressionLevel.Optimal).Open();
            var zeros = new byte[1024 * 1024];
            for (var i = 0; i < 65; i++)
                entryStream.Write(zeros);
        }

        stream.Position = 0;
        var error = Assert.Throws<InvalidDataException>(() => PatchFileSystem.LoadFromZip(stream));
        Assert.Contains("too large", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gml_Object_obj_a_Keyboard_37", 5, 37u)]
    [InlineData("gml_Object_obj_a_Trigger_0", 11, 0u)]
    [InlineData("gml_Object_obj_a_Gesture_4", 13, 4u)]
    [InlineData("gml_Object_obj_a_Draw_64", 8, 64u)]
    public void ObjectEventCodeNamesOfAllEventTypesAreParsed(string codeName, int type, uint subtype)
    {
        Assert.True(PatchService.TryParseObjectEventCodeName(codeName, out var objectName, out var eventType, out var eventSubtype));
        Assert.Equal("obj_a", objectName);
        Assert.Equal(type, eventType);
        Assert.Equal(subtype, eventSubtype);
    }

    [Fact]
    public void AnObjectWhoseNameContainsCollisionHasItsOtherEventsParsed()
    {
        Assert.True(PatchService.TryParseObjectEventCodeName("gml_Object_obj_Collision_probe_Create_0", out var objectName, out var eventType, out _));
        Assert.Equal("obj_Collision_probe", objectName);
        Assert.Equal(0, eventType);
    }

    [Theory]
    [InlineData("gml_Object_obj_hitter_7_Collision_obj_g3m_Collision_probe", "obj_hitter_7", "obj_g3m_Collision_probe")]
    [InlineData("gml_Object_obj_g3m_Collision_probe_Collision_obj_wall", "obj_g3m_Collision_probe", "obj_wall")]
    [InlineData("gml_Object_obj_hitter_7_Collision_12", "obj_hitter_7", "12")]
    [InlineData("gml_Object_obj_hitter_7_Collision_obj_ghost", "obj_hitter_7", "obj_ghost")]
    public void ACollisionNameSplitsWhereTheOwnerExistsAndTheTargetResolves(string codeName, string owner, string target)
    {
        string[] objects = ["obj_hitter_7", "obj_g3m_Collision_probe", "obj_g3m", "obj_wall"];
        Assert.True(PatchService.TrySplitCollisionName(codeName, objects.Contains, t => objects.Contains(t) || t == "12", out var objectName, out var other));
        Assert.Equal(owner, objectName);
        Assert.Equal(target, other);
    }

    [Theory]
    [InlineData("gml_Object_obj_g3m_Collision_probe_Create_0", false)]
    [InlineData("gml_Object_obj_g3m_Collision_obj_wall", true)]
    [InlineData("gml_Object_obj_g3m_Collision_probe_Collision_obj_wall", true)]
    public void AnOrdinaryEventOfAnExistingObjectIsNotACollision(string codeName, bool collision)
    {
        string[] objects = ["obj_g3m_Collision_probe", "obj_g3m", "obj_wall"];
        Assert.Equal(collision, PatchService.IsCollisionEventName(codeName, objects.Contains));
    }

    [Fact]
    public void ACollisionNameWithoutAnExistingOwnerIsNotACollisionEvent() =>
        Assert.False(PatchService.TrySplitCollisionName("gml_Object_obj_none_Collision_obj_wall", _ => false, _ => true, out _, out _));

    [Fact]
    public void PatchArchiveWithACorruptManifestIsRefused()
    {
        using MemoryStream stream = new();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(archive.CreateEntry("g3mpatch.json").Open(), Encoding.UTF8);
            writer.Write("{ not json");
        }

        stream.Position = 0;
        var error = Assert.Throws<InvalidDataException>(() => PatchFileSystem.LoadFromZip(stream));
        Assert.Contains("g3mpatch.json", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SaveToZipReplacesTheOutputAndLeavesNoTempFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var output = Path.Combine(dir, "out.g3mpatch");
            File.WriteAllText(output, "old");
            var pfs = new PatchFileSystem();
            pfs.AddTextFile("Notes/a.txt", "new");
            pfs.SaveToZip(output);

            Assert.Equal([output], Directory.GetFileSystemEntries(dir));
            using var stream = File.OpenRead(output);
            Assert.Equal("new", Encoding.UTF8.GetString(PatchFileSystem.LoadFromZip(stream, loadExactPayloads: true).ReadAllBytes("Notes/a.txt")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Sprites/a.txt", true)]
    [InlineData("../x", false)]
    [InlineData("..\\..\\x", false)]
    [InlineData("C:\\Users\\x", false)]
    [InlineData("/etc/x", false)]
    public void IsSafeNameRejectsEscapingNames(string name, bool safe)
    {
        Assert.Equal(safe, PatchFileSystem.IsSafeName(name));
    }

    [Fact]
    public void ExtractToDirectoryWritesEntriesAndRefusesUnsafeOnes()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var good = Path.Combine(dir, "good.zip");
            using (var archive = ZipFile.Open(good, ZipArchiveMode.Create))
                archive.CreateEntry("Sprites/a.txt").Open().Dispose();
            var bad = Path.Combine(dir, "bad.zip");
            using (var archive = ZipFile.Open(bad, ZipArchiveMode.Create))
                archive.CreateEntry("../escape.txt").Open().Dispose();

            PatchFileSystem.ExtractToDirectory(good, Path.Combine(dir, "out"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(File.Exists(Path.Combine(dir, "out", "Sprites", "a.txt")));
            Assert.Throws<InvalidDataException>(() => PatchFileSystem.ExtractToDirectory(bad, Path.Combine(dir, "out2"), cancellationToken: TestContext.Current.CancellationToken));
            Assert.False(File.Exists(Path.Combine(dir, "escape.txt")));

            using CancellationTokenSource cancelled = new();
            cancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() => PatchFileSystem.ExtractToDirectory(good, Path.Combine(dir, "out3"), cancelled.Token));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void LargeArchiveEntriesAreReadInChunks()
    {
        using MemoryStream stream = new();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entryStream = archive.CreateEntry("Exact/big.bin", CompressionLevel.Optimal).Open();
            var zeros = new byte[1024 * 1024];
            for (var i = 0; i < 70; i++)
                entryStream.Write(zeros);
        }

        stream.Position = 0;
        var pfs = PatchFileSystem.LoadFromZip(stream, loadExactPayloads: true);
        Assert.NotNull(pfs);
    }

    [Fact]
    public async Task ReorderAndVersionOnlyPatchesReproduceTheModifiedFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var reorderedPath = Path.Combine(directory, "reordered.win");
            var versionedPath = Path.Combine(directory, "versioned.win");
            var reorderPatchPath = Path.Combine(directory, "reorder.g3mpatch");
            var versionPatchPath = Path.Combine(directory, "version.g3mpatch");
            var reorderedOutPath = Path.Combine(directory, "reordered-out.win");
            var versionedOutPath = Path.Combine(directory, "versioned-out.win");

            using (var original = GameMakerData.CreateNew2026LTS())
            {
                original.Rooms.Add(new GameMakerRoom { Name = original.Strings.MakeString("room_alpha"), Width = 400, Height = 300 });
                original.Rooms.Add(new GameMakerRoom { Name = original.Strings.MakeString("room_beta"), Width = 500, Height = 300 });
                original.TextureGroupInfo.Add(new GameMakerTextureGroupInfo { Name = original.Strings.MakeString("tg_main") });
                original.GeneralInfo.RoomOrder.Clear();
                Write(originalPath, original);
            }

            using (var reordered = Read(originalPath))
            {
                var beta = reordered.Rooms.ByName("room_beta");
                reordered.Rooms.Remove(beta);
                reordered.Rooms.Insert(0, beta);
                Write(reorderedPath, reordered);
            }
            using (var versioned = Read(originalPath))
            {
                versioned.GeneralInfo.Build++;
                Write(versionedPath, versioned);
            }

            foreach (var (modifiedPath, patchPath, outPath) in new[] { (reorderedPath, reorderPatchPath, reorderedOutPath), (versionedPath, versionPatchPath, versionedOutPath) })
            {
                var created = await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(created.Success, created.Error);
                var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outPath, allowXdeltaFallback: false, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(applied.Success, applied.Error);
                using var expected = Read(modifiedPath);
                using var output = Read(outPath);
                Assert.Equal(expected.Rooms.Select(r => r.Name.Content), output.Rooms.Select(r => r.Name.Content));
                Assert.Equal(expected.GeneralInfo.Build, output.GeneralInfo.Build);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchDeletesSpriteReferencedOnlyByObjectDeletedInSamePatch()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "delete.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");

            using (var original = GameMakerData.CreateNew2026LTS())
            {
                var sprite = new GameMakerSprite { Name = original.Strings.MakeString("spr_ephemeral"), Width = 8, Height = 8 };
                original.Sprites.Add(sprite);
                original.GameObjects.Add(new GameMakerGameObject
                {
                    Name = original.Strings.MakeString("obj_ephemeral"),
                    Sprite = sprite
                });
                Write(originalPath, original);
            }

            using (var modified = Read(originalPath))
            {
                modified.GameObjects.Remove(modified.GameObjects.ByName("obj_ephemeral"));
                modified.Sprites.Remove(modified.Sprites.ByName("spr_ephemeral"));
                Write(modifiedPath, modified);
            }

            var created = await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var output = Read(outputPath);
            Assert.Null(output.GameObjects.ByName("obj_ephemeral"));
            Assert.Null(output.Sprites.ByName("spr_ephemeral"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchDeletesSelfReferencingGameObject()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "selfref.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");

            using (var original = GameMakerData.CreateNew2026LTS())
            {
                var selfIndex = (uint)original.GameObjects.Count;
                var selfObj = new GameMakerGameObject { Name = original.Strings.MakeString("obj_self") };
                selfObj.Events[4].Add(new GameMakerGameObject.Event { EventSubtype = selfIndex });
                original.GameObjects.Add(selfObj);
                Write(originalPath, original);

                var cycleObj = new GameMakerGameObject { Name = original.Strings.MakeString("obj_self_parent") };
                cycleObj.ParentId = cycleObj;
                original.GameObjects.Add(cycleObj);
                Assert.True(PatchService.DeleteResource(original, "GameObjects", "obj_self_parent"));
                Assert.Null(original.GameObjects.ByName("obj_self_parent"));
            }

            using (var modified = Read(originalPath))
            {
                modified.GameObjects.Remove(modified.GameObjects.ByName("obj_self"));
                Write(modifiedPath, modified);
            }

            Assert.True((await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var output = Read(outputPath);
            Assert.Null(output.GameObjects.ByName("obj_self"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchKeepsStructuralOutputAndWarnsWhenHashMismatchXdeltaRetryFails()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "mismatch.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");

            using (var data = GameMakerData.CreateNew2026LTS())
            {
                Write(originalPath, data);
                data.Rooms[0].Width = 1440;
                Write(modifiedPath, data);
            }

            Assert.True((await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);

            using (var archive = ZipFile.Open(patchPath, ZipArchiveMode.Update))
            {
                var manifestEntry = archive.GetEntry("g3mpatch.json")!;
                G3MPatchManifest manifest;
                using (var stream = manifestEntry.Open())
                    manifest = JsonSerializer.Deserialize<G3MPatchManifest>(stream)!;
                manifest.Modified!.Md5 = "00000000000000000000000000000000";
                manifestEntry.Delete();
                using (var writer = new StreamWriter(archive.CreateEntry("g3mpatch.json").Open(), Encoding.UTF8))
                    writer.Write(JsonSerializer.Serialize(manifest));
                using (var xdeltaWriter = new StreamWriter(archive.CreateEntry("Xdelta/fallback.xdelta").Open(), Encoding.UTF8))
                    xdeltaWriter.Write("invalid-xdelta");
            }

            var missingXdelta = Path.Combine(directory, "missing-xdelta");
            using (XDeltaService.UseExecutable(missingXdelta))
            {
                var result = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, allowXdeltaFallback: true, verifyModifiedHash: true, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(result.Success, result.Error);
                Assert.True(File.Exists(outputPath));
                Assert.Contains(result.Warnings, w => w.Contains("Output hash differs", StringComparison.Ordinal));
                Assert.Contains(result.Warnings, w => w.Contains("Xdelta fallback failed", StringComparison.Ordinal));
            }

            using var output = Read(outputPath);
            Assert.Equal(1440u, output.Rooms[0].Width);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchCompilesCodeAgainstIndicesAfterDeletions()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "delete-and-code.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");
            const string codeName = "gml_Script_use_b";

            using (var original = GameMakerData.CreateNew2026LTS())
            {
                original.Sprites.Add(new GameMakerSprite { Name = original.Strings.MakeString("spr_a"), Width = 1, Height = 1 });
                original.Sprites.Add(new GameMakerSprite { Name = original.Strings.MakeString("spr_b"), Width = 1, Height = 1 });
                Write(originalPath, original);
            }
            using (var modified = Read(originalPath))
            {
                modified.Sprites.Remove(modified.Sprites.ByName("spr_a"));
                CodeImportGroup group = new(modified);
                group.QueueReplace(codeName, "return sprite_get_width(spr_b);");
                group.Import();
                Write(modifiedPath, modified);
            }

            var created = await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var output = Read(outputPath);
            Assert.Null(output.Sprites.ByName("spr_a"));
            var spriteIndex = output.Sprites.IndexOf(output.Sprites.ByName("spr_b"));
            var code = output.Code.ByName(codeName);
            var reference = Assert.Single(code.Instructions, i => i.Kind == GameMakerInstruction.Opcode.Break && i.ExtendedKind == (short)IGMInstruction.ExtendedOpcode.PushReference);
            Assert.Equal(spriteIndex, reference.IntArgument & 0xFFFFFF);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void PatchAssemblyWithoutRootCountsKeepsTheVariableBindingOlderPatchesWereMadeWith()
    {
        // G3MLib 1.1.9 and older wrote no root counts line; their patches were made against unshared variable name strings
        Assert.False(PatchService.UsesSharedVariableNames(new() { ["gml_Script_a"] = ".localvar 0 arguments 3\npushi.e 1\nret.i" }));
        Assert.True(PatchService.UsesSharedVariableNames(new() { ["gml_Script_a"] = "; root locals=1 argc=0 weird=0\n.localvar 0 arguments 3\nret.i" }));
        // A patch with no assembly, or with any root entry made the old way, keeps the old binding; child entries never carry the line
        Assert.False(PatchService.UsesSharedVariableNames([]));
        Assert.False(PatchService.UsesSharedVariableNames(new() { ["gml_Script_a"] = "; root locals=1 argc=0 weird=0\nret.i", ["gml_Script_b"] = "ret.i" }));
        Assert.True(PatchService.UsesSharedVariableNames(new() { ["gml_GlobalScript_a"] = "; root locals=1 argc=0 weird=0\nret.i", ["gml_GlobalScript_a/gml_Script_f"] = "ret.i" }));
    }

    private static async Task<GameMakerData> ApplyTagPatchAsync(string directory, Action<GameMakerData> makeOriginal, Action<GameMakerData> modify)
    {
        var originalPath = Path.Combine(directory, "original.win");
        var modifiedPath = Path.Combine(directory, "modified.win");
        var patchPath = Path.Combine(directory, "tags.g3mpatch");
        var outputPath = Path.Combine(directory, "output.win");
        using (var original = GameMakerData.CreateNew2026LTS())
        {
            makeOriginal(original);
            Write(originalPath, original);
        }
        using (var modified = Read(originalPath))
        {
            modify(modified);
            Write(modifiedPath, modified);
        }
        Assert.True((await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
        var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(applied.Success, applied.Error);
        return Read(outputPath);
    }

    [Fact]
    public async Task ApplyPatchPutsTheTagsOfANewSpriteOnThatSprite()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-newtag-").FullName;
        try
        {
            const int spriteTagType = 1 << 24;
            using var output = await ApplyTagPatchAsync(directory,
                original =>
                {
                    original.Sprites.Add(new GameMakerSprite { Name = original.Strings.MakeString("spr_a"), Width = 1, Height = 1 });
                    original.Tags.AssetTags[spriteTagType | 0] = [original.Strings.MakeString("old")];
                },
                modified =>
                {
                    modified.Sprites.Add(new GameMakerSprite { Name = modified.Strings.MakeString("spr_new"), Width = 1, Height = 1 });
                    modified.Tags.AssetTags[spriteTagType | 1] = [modified.Strings.MakeString("new")];
                });

            Assert.Equal("old", Assert.Single(output.Tags.AssetTags[spriteTagType | output.Sprites.IndexOf(output.Sprites.ByName("spr_a"))]).Content);
            Assert.Equal("new", Assert.Single(output.Tags.AssetTags[spriteTagType | output.Sprites.IndexOf(output.Sprites.ByName("spr_new"))]).Content);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchKeepsTheTagsOfTwoSpritesWithTheSameNameApart()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-duptag-").FullName;
        try
        {
            const int spriteTagType = 1 << 24;
            using var output = await ApplyTagPatchAsync(directory,
                original =>
                {
                    original.Sprites.Add(new GameMakerSprite { Name = original.Strings.MakeString("spr_dup"), Width = 1, Height = 1 });
                    original.Sprites.Add(new GameMakerSprite { Name = original.Strings.MakeString("spr_dup"), Width = 2, Height = 2 });
                    original.Tags.AssetTags[spriteTagType | 0] = [original.Strings.MakeString("first")];
                    original.Tags.AssetTags[spriteTagType | 1] = [original.Strings.MakeString("second")];
                },
                modified =>
                {
                    modified.Sprites.Insert(0, new GameMakerSprite { Name = modified.Strings.MakeString("spr_new"), Width = 1, Height = 1 });
                    var first = modified.Tags.AssetTags[spriteTagType | 0];
                    var second = modified.Tags.AssetTags[spriteTagType | 1];
                    modified.Tags.AssetTags.Clear();
                    modified.Tags.AssetTags[spriteTagType | 1] = first;
                    modified.Tags.AssetTags[spriteTagType | 2] = second;
                });

            Assert.Equal("first", Assert.Single(output.Tags.AssetTags[spriteTagType | 1]).Content);
            Assert.Equal("second", Assert.Single(output.Tags.AssetTags[spriteTagType | 2]).Content);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static TheoryData<string> TypesNamedByFolder => ["Backgrounds", "Fonts", "Paths", "Rooms", "Sounds", "Timelines", "Shaders", "AnimationCurves", "Sequences", "ParticleSystems", "Extensions", "AudioGroups", "FilterEffects", "Tilesets"];

    private static void AddPage(GameMakerData data)
    {
        data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(16, 16).ConvertToPng() }, TextureWidth = 16, TextureHeight = 16 });
        data.TexturePageItems.Add(new GameMakerTexturePageItem { TexturePage = data.EmbeddedTextures[0], SourceWidth = 1, SourceHeight = 1, TargetWidth = 1, TargetHeight = 1, BoundingWidth = 1, BoundingHeight = 1 });
    }

    private static GameMakerNamedResource NewResource(GameMakerData data, string type)
    {
        GameMakerString text = data.Strings.MakeString("x");
        if (type == "Sounds" && data.AudioGroups.Count == 0)
            data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("audiogroup_default") });
        if (type == "Fonts" && data.TexturePageItems.Count == 0)
            AddPage(data);
        return type switch
        {
            "Backgrounds" => new GameMakerBackground { GMS2TileWidth = 0, GMS2TileHeight = 0, GMS2TileCount = 1, GMS2ItemsPerTileCount = 1, GMS2TileIds = [new GameMakerBackground.TileID()] },
            "Tilesets" => new GameMakerBackground { GMS2TileWidth = 8, GMS2TileHeight = 8, GMS2TileCount = 1, GMS2ItemsPerTileCount = 1, GMS2TileIds = [new GameMakerBackground.TileID()] },
            "Fonts" => new GameMakerFont { DisplayName = text, Texture = data.TexturePageItems[0], Glyphs = [new GameMakerFont.Glyph()] },
            "Paths" => new GameMakerPath(),
            "Rooms" => new GameMakerRoom { Caption = text },
            "Sounds" => new GameMakerSound { Type = text, File = text, AudioID = -1, Flags = GameMakerSound.AudioEntryFlags.Regular, AudioGroup = data.AudioGroups[0] },
            "Timelines" => new GameMakerTimeline(),
            "Shaders" => new GameMakerShader { GLSL_ES_Fragment = text, GLSL_ES_Vertex = text, GLSL_Fragment = text, GLSL_Vertex = text, HLSL9_Fragment = text, HLSL9_Vertex = text },
            "AnimationCurves" => new GameMakerAnimationCurve { Channels = [] },
            "Sequences" => new GameMakerSequence { BroadcastMessages = [], Moments = [], Tracks = [], FunctionIDs = [] },
            "ParticleSystems" => new GameMakerParticleSystem(),
            "Extensions" => new GameMakerExtension { FolderName = text, ClassName = text },
            "AudioGroups" => new GameMakerAudioGroup { Path = text },
            "Sprites" => new GameMakerSprite { Height = 1 },
            "GameObjects" => new GameMakerGameObject(),
            "ParticleSystemEmitters" => new GameMakerParticleSystemEmitter(),
            _ => new GameMakerFilterEffect { Value = text }
        };
    }

    private static void SetMark(GameMakerData data, GameMakerNamedResource resource, int mark)
    {
        var text = data.Strings.MakeString(mark.ToString(CultureInfo.InvariantCulture));
        switch (resource)
        {
            case GameMakerBackground background: (background.GMS2OutputBorderX, background.Transparent, background.Smooth) = ((uint)mark, (mark & 1) != 0, (mark & 2) != 0); break;
            case GameMakerFont font: font.DisplayName = text; break;
            case GameMakerPath path: path.Precision = (uint)mark; break;
            case GameMakerRoom room: room.Width = (uint)mark; break;
            case GameMakerSound sound: sound.Volume = mark; break;
            case GameMakerTimeline timeline:
                timeline.Moments.Clear();
                for (var i = 0; i < mark; i++)
                    timeline.Moments.Add(new GameMakerTimeline.GameMakerTimelineMoment { Step = (uint)i, Event = [] });
                break;
            case GameMakerShader shader: shader.GLSL_ES_Vertex = text; break;
            case GameMakerAnimationCurve curve: curve.GraphType = (GameMakerAnimationCurve.GraphTypeEnum)mark; break;
            case GameMakerSequence sequence: sequence.Length = mark; break;
            case GameMakerParticleSystem system: system.OriginX = mark; break;
            case GameMakerExtension extension: extension.ClassName = text; break;
            case GameMakerAudioGroup group: group.Path = text; break;
            case GameMakerSprite sprite: sprite.Width = (uint)mark; break;
            case GameMakerGameObject gameObject: gameObject.Depth = mark; break;
            case GameMakerParticleSystemEmitter emitter: emitter.EmitCount = mark; break;
            case GameMakerFilterEffect effect: effect.Value = text; break;
        }
    }

    private static int MarkOf(GameMakerNamedResource resource) => resource switch
    {
        GameMakerBackground { GMS2TileWidth: > 0 } tileset => (int)tileset.GMS2OutputBorderX,
        GameMakerBackground background => (background.Transparent ? 1 : 0) + (background.Smooth ? 2 : 0),
        GameMakerFont font => int.Parse(font.DisplayName.Content, CultureInfo.InvariantCulture),
        GameMakerPath path => (int)path.Precision,
        GameMakerRoom room => (int)room.Width,
        GameMakerSound sound => (int)sound.Volume,
        GameMakerTimeline timeline => timeline.Moments.Count,
        GameMakerShader shader => int.Parse(shader.GLSL_ES_Vertex.Content, CultureInfo.InvariantCulture),
        GameMakerAnimationCurve curve => (int)curve.GraphType,
        GameMakerSequence sequence => (int)sequence.Length,
        GameMakerParticleSystem system => system.OriginX,
        GameMakerExtension extension => int.Parse(extension.ClassName.Content, CultureInfo.InvariantCulture),
        GameMakerSprite sprite => (int)sprite.Width,
        GameMakerGameObject gameObject => gameObject.Depth,
        GameMakerParticleSystemEmitter emitter => (int)emitter.EmitCount,
        GameMakerAudioGroup group => int.Parse(group.Path.Content, CultureInfo.InvariantCulture),
        _ => int.Parse(((GameMakerFilterEffect)resource).Value.Content, CultureInfo.InvariantCulture)
    };

    private const string LowerName = "res_case";
    private const string UpperName = "RES_CASE";

    public static TheoryData<string> TypesWithCaseOnlyNames => [.. TypesNamedByFolder.Select(row => (string)row), "Sprites", "GameObjects", "ParticleSystemEmitters"];

    // "r1R2" is a resource of the lower-case name with the mark 1, then one of the upper-case name with the mark 2
    private static void SetCaseOnlyPair(GameMakerData data, string type, string pair)
    {
        var list = ListOf(data, type);
        Dictionary<string, GameMakerNamedResource> known = list.OfType<GameMakerNamedResource>().Where(r => r.Name?.Content is LowerName or UpperName).ToDictionary(r => r.Name.Content);
        var position = list.Count - known.Count;
        foreach (var resource in known.Values)
            list.Remove(resource);
        for (var i = 0; i < pair.Length; i += 2)
        {
            var name = pair[i] == 'r' ? LowerName : UpperName;
            if (!known.TryGetValue(name, out var resource))
            {
                resource = NewResource(data, type);
                resource.Name = data.Strings.MakeString(name);
            }
            SetMark(data, resource, pair[i + 1] - '0');
            list.Insert(position++, resource);
        }
    }

    private static string CaseOnlyMarks(GameMakerData data, string type) =>
        string.Concat(ListOf(data, type).OfType<GameMakerNamedResource>().Where(r => r.Name?.Content is LowerName or UpperName)
            .OrderByDescending(r => r.Name.Content, StringComparer.Ordinal).Select(r => $"{(r.Name.Content == LowerName ? 'r' : 'R')}{MarkOf(r)}"));

    private static string WriteCaseOnlyPair(string directory, string file, string type, string pair, string from = null)
    {
        var path = Path.Combine(directory, file);
        using var data = from == null ? GameMakerData.CreateNew2026LTS() : Read(from);
        SetCaseOnlyPair(data, type, pair);
        Write(path, data);
        return path;
    }

    private static async Task<string> PatchAsync(string original, string modified)
    {
        var patch = Path.ChangeExtension(modified, ".g3mpatch");
        var created = await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        return patch;
    }

    public static TheoryData<string, string, string, string, string> CaseOnlyPatches
    {
        get
        {
            TheoryData<string, string, string, string, string> rows = [];
            foreach (var type in TypesWithCaseOnlyNames.Select(row => (string)row))
            {
                // the file the patch is made from, the changed file, the file it is applied to, the result
                foreach (var (original, modified, target, result) in new[]
                {
                    ("r1R2", "r3R2", "r1R2", "r3R2"), ("r1R2", "r1R3", "r1R2", "r1R3"), ("R1r2", "R0r3", "R1r2", "r3R0"),
                    ("R1", "R1r2", "R1", "r2R1"), ("R1", "r2R1", "R1", "r2R1"), ("R1", "r2R3", "R1", "r2R3"), ("r1", "r1R2", "r1", "r1R2"),
                    ("", "r1R2", "", "r1R2"), ("", "r1", "R2", "r1R2"),
                    ("r1R2", "r1R3", "R2", "R3"), ("r1R2", "r1R3", "R2r1", "r1R3"), ("R1r2", "R1r3", "r2R1", "r3R1")
                })
                {
                    // A patch carries all tilesets or none, so it also adds the one it did not change
                    if (type != "Tilesets" || target != "R2" || original.Length == 0)
                        rows.Add(type, original, modified, target, result);
                }
            }
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(CaseOnlyPatches))]
    public async Task APatchKeepsNamesThatDifferOnlyInCaseApart(string type, string originalPair, string modifiedPair, string targetPair, string expected)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-casename-").FullName;
        try
        {
            var original = WriteCaseOnlyPair(directory, "original.win", type, originalPair);
            var patch = await PatchAsync(original, WriteCaseOnlyPair(directory, "modified.win", type, modifiedPair, original));
            var target = WriteCaseOnlyPair(directory, "target.win", type, targetPair, targetPair == originalPair ? original : null);
            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(target, patch, output, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var result = Read(output);
            Assert.Equal(expected, CaseOnlyMarks(result, type));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static TheoryData<string, string, string, string, string> CaseOnlyMerges
    {
        get
        {
            TheoryData<string, string, string, string, string> rows = [];
            foreach (var type in TypesWithCaseOnlyNames.Select(row => (string)row))
            {
                foreach (var (original, first, second, result) in new[]
                {
                    ("r1R2", "r3R2", "r1R3", "r3R3"), ("r1R2", "r1R3", "r3R2", "r3R3"),
                    ("", "r1", "R2", "r1R2"), ("", "R2", "r1", "r1R2"), ("R1", "R1r2", "R3", "r2R3"), ("R1", "R3", "r2R1", "r2R3"),
                    ("", "r1R2", "R3", "r1R3"), ("", "R3", "r1R2", "r1R2")
                })
                {
                    // The tilesets of the last patch win as a whole, and objects that two patches add match by their place
                    if (type == "Tilesets" && original.Length > 0 && first != "R1r2" || type == "GameObjects" && original.Length == 0 && first.Length + second.Length > 4)
                        continue;
                    rows.Add(type, original, first, second, result);
                }
            }
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(CaseOnlyMerges))]
    public async Task AMergeKeepsNamesThatDifferOnlyInCaseApart(string type, string originalPair, string firstPair, string secondPair, string expected)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-casemerge-").FullName;
        try
        {
            var original = WriteCaseOnlyPair(directory, "original.win", type, originalPair);
            List<string> patches =
            [
                await PatchAsync(original, WriteCaseOnlyPair(directory, "first.win", type, firstPair, original)),
                await PatchAsync(original, WriteCaseOnlyPair(directory, "second.win", type, secondPair, original))
            ];
            var output = Path.Combine(directory, "out.win");
            var mergedPatch = Path.Combine(directory, "merged.g3mpatch");
            var merged = await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output, OutputPath = mergedPatch }, TestContext.Current.CancellationToken);
            Assert.True(merged.Success, merged.Error);
            using (var result = Read(output))
                Assert.Equal(expected, CaseOnlyMarks(result, type));

            var fromPatch = Path.Combine(directory, "frompatch.win");
            var applied = await PatchService.ApplyPatchAsync(original, mergedPatch, fromPatch, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var again = Read(fromPatch);
            Assert.Equal(expected, CaseOnlyMarks(again, type));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [MemberData(nameof(TypesWithCaseOnlyNames))]
    public void NamesThatDifferOnlyInCaseStayApartThroughExportAndImport(string type)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-casefolder-").FullName;
        try
        {
            var original = WriteCaseOnlyPair(directory, "original.win", type, "r1R2");
            var modified = WriteCaseOnlyPair(directory, "modified.win", type, "r3R0", original);
            var exported = Path.Combine(directory, "export");
            using (var data = Read(modified))
                ResourceExportService.ExportTypes(data, exported, modified, [type], TestContext.Current.CancellationToken);
            foreach (var (target, only, expected) in new[] { ("r1R2", (string)null, "r3R0"), ("R2", null, "r3R0"), ("R2r1", null, "r3R0"), ("r1R2", UpperName, "r1R0"), ("r1R2", LowerName, "r3R2") })
            {
                using var data = Read(WriteCaseOnlyPair(directory, "target.win", type, target));
                var folder = Path.Combine(exported, type);
                if (only == null)
                    Assert.True(ResourceImportService.Import(type, data, folder, TestContext.Current.CancellationToken));
                else
                    ResourceImportService.Import(type, data, folder, [only], cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal(expected, CaseOnlyMarks(data, type));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string WriteCaseOnlyScripts(string directory, string file, int? lower, int? upper, string from = null)
    {
        var path = Path.Combine(directory, file);
        using var data = from == null ? GameMakerData.CreateNew2026LTS() : Read(from);
        CodeImportGroup group = new(data);
        if (lower is { } lowerMark)
            group.QueueReplace("gml_GlobalScript_scr_case", $"global.lower = {lowerMark};\nfunction fn_case() {{ return {lowerMark}; }}");
        if (upper is { } upperMark)
            group.QueueReplace("gml_GlobalScript_SCR_CASE", $"global.upper = {upperMark};\nfunction FN_CASE() {{ return {upperMark}; }}");
        group.Import();
        Write(path, data);
        return path;
    }

    private static void AssertCaseOnlyScripts(GameMakerData data, int lower, int upper)
    {
        GlobalDecompileContext context = new(data);
        foreach (var (script, function, variable, mark) in new[] { ("scr_case", "fn_case", "lower", lower), ("SCR_CASE", "FN_CASE", "upper", upper) })
        {
            var code = Assert.Single(data.Code, c => c.Name.Content == "gml_GlobalScript_" + script);
            var text = new DecompileContext(context, code).DecompileToString();
            Assert.Contains($"global.{variable} = {mark};", text, StringComparison.Ordinal);
            Assert.Contains($"function {function}()", text, StringComparison.Ordinal);
            Assert.Contains($"return {mark};", text, StringComparison.Ordinal);
            Assert.Same(code, Assert.Single(data.Code, c => c.Name.Content == "gml_Script_" + function).ParentEntry);
            Assert.Single(data.Scripts, s => s.Name.Content == "gml_Script_" + function);
            Assert.Single(data.Functions, f => f.Name.Content == "gml_Script_" + function);
        }
    }

    [Theory]
    [InlineData(1, 1, 2, 3)]
    [InlineData(1, 1, 2, 1)]
    [InlineData(1, 1, 1, 2)]
    [InlineData(1, null, 1, 2)]
    [InlineData(null, 1, 2, 1)]
    [InlineData(null, null, 1, 2)]
    public async Task ScriptsThatDifferOnlyInCaseStayApart(int? originalLower, int? originalUpper, int lower, int upper)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-casecode-").FullName;
        try
        {
            var original = WriteCaseOnlyScripts(directory, "original.win", originalLower, originalUpper);
            var modified = WriteCaseOnlyScripts(directory, "modified.win", lower == originalLower ? null : lower, upper == originalUpper ? null : upper, original);
            using (var data = Read(modified))
                AssertCaseOnlyScripts(data, lower, upper);
            var patch = await PatchAsync(original, modified);
            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using (var result = Read(output))
                AssertCaseOnlyScripts(result, lower, upper);

            List<string> patches =
            [
                await PatchAsync(original, WriteCaseOnlyScripts(directory, "first.win", lower, null, original)),
                await PatchAsync(original, WriteCaseOnlyScripts(directory, "second.win", null, upper, original))
            ];
            foreach (var codeMerge in new[] { false, true })
            {
                var merged = await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output, UseCodeMerge = codeMerge, UsePropertyMerge = codeMerge }, TestContext.Current.CancellationToken);
                Assert.True(merged.Success, merged.Error);
                Assert.Equal(0, merged.TotalConflicts);
                using var result = Read(output);
                AssertCaseOnlyScripts(result, lower, upper);
                Assert.Equal(["gml_GlobalScript_SCR_CASE", "gml_GlobalScript_scr_case"], result.GlobalInitScripts.Select(script => script.Code.Name.Content).Order(StringComparer.Ordinal));
            }

            var exported = Path.Combine(directory, "export");
            using (var data = Read(modified))
                ResourceExportService.ExportTypes(data, exported, modified, ["CodeEntries", "Scripts"], TestContext.Current.CancellationToken);
            using (var data = Read(original))
            {
                Assert.True(ResourceImportService.Import("CodeEntries", data, Path.Combine(exported, "CodeEntries"), TestContext.Current.CancellationToken));
                Assert.True(ResourceImportService.Import("Scripts", data, Path.Combine(exported, "Scripts"), TestContext.Current.CancellationToken));
                AssertCaseOnlyScripts(data, lower, upper);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RemovingOneOfTwoScriptsThatDifferOnlyInCaseKeepsTheOther()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-casegone-").FullName;
        try
        {
            string Make(string file, params string[] names)
            {
                var path = Path.Combine(directory, file);
                using var data = GameMakerData.CreateNew2026LTS();
                foreach (var name in names)
                    data.Scripts.Add(new GameMakerScript { Name = data.Strings.MakeString(name) });
                Write(path, data);
                return path;
            }
            foreach (var (number, before, after) in new[] { (0, (string[])["scr_a", "SCR_A"], (string[])["SCR_A"]), (1, ["scr_a", "SCR_A"], ["scr_a"]), (2, ["SCR_A"], ["scr_a", "SCR_A"]) })
            {
                var original = Make($"original{number}.win", before);
                var patch = await PatchAsync(original, Make($"modified{number}.win", after));
                var output = Path.Combine(directory, "out.win");
                var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(applied.Success, applied.Error);
                using var result = Read(output);
                Assert.Equal(after, result.Scripts.Select(s => s.Name.Content));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ScriptsThatShareANameAndDifferInCaseStayApart()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-casesame-").FullName;
        try
        {
            string[] names = ["scr_a", "scr_a", "SCR_A", "SCR_A", "SCR_A__2", "Scr_a"];
            string Make(string file, int changed)
            {
                var path = Path.Combine(directory, file);
                using var data = GameMakerData.CreateNew2026LTS();
                for (var i = 0; i <= names.Length; i++)
                    data.Code.Add(new GameMakerCode { Name = data.Strings.MakeString("code_" + i) });
                for (var i = 0; i < names.Length; i++)
                    data.Scripts.Add(new GameMakerScript { Name = data.Strings.MakeString(names[i]), Code = data.Code[i == changed ? names.Length : i] });
                Write(path, data);
                return path;
            }
            var original = Make("original.win", -1);
            for (var i = 0; i < names.Length; i++)
            {
                var expected = names.Select((name, j) => (name, "code_" + (j == i ? names.Length : j)));
                var modified = Make("modified.win", i);
                var output = Path.Combine(directory, "out.win");
                var applied = await PatchService.ApplyPatchAsync(original, await PatchAsync(original, modified), output, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(applied.Success, applied.Error);
                using (var result = Read(output))
                    Assert.Equal(expected, result.Scripts.Select(script => (script.Name.Content, script.Code.Name.Content)));

                var exported = Path.Combine(directory, "export" + i);
                using (var data = Read(modified))
                    ResourceExportService.ExportTypes(data, exported, modified, ["Scripts"], TestContext.Current.CancellationToken);
                using var target = Read(original);
                Assert.True(ResourceImportService.Import("Scripts", target, Path.Combine(exported, "Scripts"), TestContext.Current.CancellationToken));
                Assert.Equal(expected, target.Scripts.Select(script => (script.Name.Content, script.Code.Name.Content)));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ASequenceFolderWithAPlaceImportsIntoTheSequenceAtThatPlace()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqplace-").FullName;
        try
        {
            using var data = GameMakerData.CreateNew2026LTS();
            foreach (var mark in new[] { 1, 2, 3 })
            {
                var sequence = NewResource(data, "Sequences");
                sequence.Name = data.Strings.MakeString("seq_a");
                SetMark(data, sequence, mark);
                data.Sequences.Add((GameMakerSequence)sequence);
            }
            ResourceExportService.ExportSequences(data, directory);
            foreach (var sequence in data.Sequences)
                sequence.Length = 9;
            Directory.Delete(Path.Combine(directory, "Sequences", "seq_a__idx0000"), recursive: true);
            Directory.Delete(Path.Combine(directory, "Sequences", "seq_a__idx0002"), recursive: true);
            Assert.True(ResourceImportService.Import("Sequences", data, Path.Combine(directory, "Sequences"), TestContext.Current.CancellationToken));
            Assert.Equal([9f, 2f, 9f], data.Sequences.Select(sequence => sequence.Length));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("Sprites/spr_a/spr_a.json", true)]
    [InlineData("Sprites/spr_a__idx0001/spr_a__idx0001.json", true)]
    [InlineData("Sprites/spr_a__idxExtra/spr_a__idxExtra.json", false)]
    [InlineData("Sprites/spr_a__idx/spr_a__idx.json", false)]
    [InlineData("Sprites/SPR_A/SPR_A.json", false)]
    [InlineData("Sprites/spr_ab/spr_ab.json", false)]
    public void APatchHasTheFilesOfASpriteOnlyInItsOwnFolders(string path, bool expected)
    {
        PatchFileSystem patch = new();
        patch.AddTextFile(path, "{}");
        Assert.Equal(expected, MergeService.PatchHasResourcePayload(patch, "Sprites", "spr_a"));
    }

    [Fact]
    public async Task ASpriteNamedLikeANumberedFolderKeepsItsOwnFolder()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-idxname-").FullName;
        try
        {
            string Make(string file, params uint[] widths)
            {
                var path = Path.Combine(directory, file);
                using var data = GameMakerData.CreateNew2026LTS();
                foreach (var (name, width) in new[] { "a", "a", "a__idx0000" }.Zip(widths))
                    data.Sprites.Add(new GameMakerSprite { Name = data.Strings.MakeString(name), Width = width, Height = 1 });
                Write(path, data);
                return path;
            }
            var original = Make("original.win", 1, 2, 3);
            foreach (var widths in new uint[][] { [4, 2, 3], [1, 4, 3], [1, 2, 4], [4, 5, 6] })
            {
                var patch = await PatchAsync(original, Make("modified.win", widths));
                var output = Path.Combine(directory, "out.win");
                var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(applied.Success, applied.Error);
                using var result = Read(output);
                Assert.Equal(widths, result.Sprites.Select(s => s.Width));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static TheoryData<string> TilesetProperties => [nameof(GameMakerBackground.Transparent), nameof(GameMakerBackground.Smooth), nameof(GameMakerBackground.Preload), nameof(GameMakerBackground.GMS2TileSeparationX), nameof(GameMakerBackground.GMS2TileSeparationY), nameof(GameMakerBackground.GMS2ItemsPerTileCount), nameof(GameMakerBackground.GMS2TileIds), nameof(GameMakerBackground.GMS2FrameLength)];

    [Theory]
    [MemberData(nameof(TilesetProperties))]
    public async Task APatchCarriesAnyChangedPropertyOfATileset(string property)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-tileset-").FullName;
        try
        {
            static string Value(GameMakerBackground tileset, string property) => property == nameof(GameMakerBackground.GMS2TileIds)
                ? string.Join(",", tileset.GMS2TileIds.Select(id => id.ID))
                : Convert.ToString(typeof(GameMakerBackground).GetProperty(property).GetValue(tileset), CultureInfo.InvariantCulture);
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.Backgrounds.Add(new GameMakerBackground { Name = data.Strings.MakeString("ts_a"), GMS2TileWidth = 8, GMS2TileHeight = 8, GMS2TileCount = 2, GMS2ItemsPerTileCount = 1, GMS2TileIds = [new GameMakerBackground.TileID(), new GameMakerBackground.TileID { ID = 1 }] });
                Write(original, data);
            }
            var modified = Path.Combine(directory, "modified.win");
            string expected;
            using (var data = Read(original))
            {
                var tileset = data.Backgrounds.ByName("ts_a");
                var info = typeof(GameMakerBackground).GetProperty(property);
                if (property == nameof(GameMakerBackground.GMS2TileIds))
                    tileset.GMS2TileIds[1].ID = 5;
                else if (info.PropertyType == typeof(bool))
                    info.SetValue(tileset, !(bool)info.GetValue(tileset));
                else
                    info.SetValue(tileset, Convert.ChangeType(2, info.PropertyType, CultureInfo.InvariantCulture));
                if (property == nameof(GameMakerBackground.GMS2ItemsPerTileCount))
                    tileset.GMS2TileIds = [.. Enumerable.Range(0, 4).Select(id => new GameMakerBackground.TileID { ID = (uint)id })];
                expected = Value(tileset, property);
                Write(modified, data);
            }
            var patch = await PatchAsync(original, modified);
            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var result = Read(output);
            Assert.Equal(expected, Value(result.Backgrounds.ByName("ts_a"), property));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // A mark of each tileset: its border, whether its tile ids and transparency changed, the colour of its picture
    private static string TilesetMarks(GameMakerData data, string directory)
    {
        var exported = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        ResourceExportService.ExportTilesets(data, exported);
        return string.Join(' ', data.Backgrounds.Select(tileset => $"{tileset.Name.Content}:{tileset.GMS2OutputBorderX}{(tileset.GMS2TileIds[0].ID != 0 ? "i" : "")}{(tileset.Transparent ? "t" : "")}{GMImage.FromPng(File.ReadAllBytes(Path.Combine(exported, "Tilesets", tileset.Name.Content + ".png"))).ConvertToRawBgra().GetRawImageData()[0]}"));
    }

    private static string WriteTilesets(string directory, string file, string from, Action<GameMakerData> change)
    {
        var path = Path.Combine(directory, file);
        using var data = from == null ? GameMakerData.CreateNew2026LTS() : Read(from);
        if (from == null)
        {
            var image = new GMImage(16, 16);
            var pixels = image.GetRawImageData();
            for (var i = 0; i < pixels.Length; i += 4)
                (pixels[i], pixels[i + 3]) = ((byte)(i / 4 % 16 / 4), 255);
            AddPage(data);
            data.EmbeddedTextures[0].TextureData.Image = image.ConvertToPng();
            data.TexturePageItems.Clear();
            for (var i = 0; i < 2; i++)
            {
                data.TexturePageItems.Add(new GameMakerTexturePageItem { TexturePage = data.EmbeddedTextures[0], SourceX = (ushort)(i * 4), SourceWidth = 4, SourceHeight = 4, TargetWidth = 4, TargetHeight = 4, BoundingWidth = 4, BoundingHeight = 4 });
                var tileset = (GameMakerBackground)NewResource(data, "Tilesets");
                (tileset.Name, tileset.Texture) = (data.Strings.MakeString(i == 0 ? "ts_x" : "ts_y"), data.TexturePageItems[i]);
                data.Backgrounds.Add(tileset);
            }
        }
        change(data);
        Write(path, data);
        return path;
    }

    // Older versions put all tilesets into a patch that changes one
    private static void AddAllTilesets(string patch, string modified, string directory)
    {
        var exported = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        using (var data = Read(modified))
            ResourceExportService.ExportTilesets(data, exported);
        using var archive = ZipFile.Open(patch, ZipArchiveMode.Update);
        var folder = Assert.Single(archive.Entries.Select(entry => Path.GetDirectoryName(entry.FullName).Replace('\\', '/')).Where(name => name.EndsWith("Tilesets", StringComparison.Ordinal)).Distinct());
        foreach (var file in Directory.GetFiles(Path.Combine(exported, "Tilesets")))
        {
            archive.Entries.FirstOrDefault(entry => entry.FullName == folder + "/" + Path.GetFileName(file))?.Delete();
            archive.CreateEntryFromFile(file, folder + "/" + Path.GetFileName(file));
        }
    }

    public static TheoryData<bool, bool, bool, bool> TilesetMerges
    {
        get
        {
            TheoryData<bool, bool, bool, bool> rows = [];
            for (var bits = 0; bits < 16; bits++)
                rows.Add((bits & 1) != 0, (bits & 2) != 0, (bits & 4) != 0, (bits & 8) != 0);
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(TilesetMerges))]
    public async Task AMergeKeepsTheTilesetsThatEachPatchChanged(bool sequential, bool reverse, bool firstCarriesAll, bool secondCarriesAll)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-tilemerge-").FullName;
        try
        {
            var original = WriteTilesets(directory, "original.win", null, _ => { });
            async Task<string> Make(string name, bool carriesAll, Action<GameMakerBackground, GameMakerBackground> change)
            {
                var modified = WriteTilesets(directory, name + ".win", original, data => change(data.Backgrounds.ByName("ts_x"), data.Backgrounds.ByName("ts_y")));
                var patch = await PatchAsync(original, modified);
                if (carriesAll)
                    AddAllTilesets(patch, modified, directory);
                return patch;
            }
            async Task<(string Marks, int Conflicts)> Merge(params string[] patches)
            {
                if (reverse)
                    Array.Reverse(patches);
                var output = Path.Combine(directory, "out.win");
                var merged = await MergeService.MergePatchesAsync(original, [.. patches], new MergeOptions { ApplyPath = output, UseSequentialMerge = sequential }, TestContext.Current.CancellationToken);
                Assert.True(merged.Success, merged.Error);
                using var result = Read(output);
                return (TilesetMarks(result, directory), merged.TotalConflicts);
            }
            var first = await Make("first", firstCarriesAll, (x, _) => (x.GMS2OutputBorderX, x.Texture.SourceX) = (3, 8));
            var second = await Make("second", secondCarriesAll, (_, y) =>
            {
                y.GMS2TileIds[0].ID = 1;
                y.Transparent = true;
            });
            var third = await Make("third", secondCarriesAll, (x, _) => x.GMS2OutputBorderX = 5);
            Assert.Equal(("ts_x:32 ts_y:2it1", 0), await Merge(first, second));
            Assert.Equal((reverse ? "ts_x:32 ts_y:21" : "ts_x:52 ts_y:21", sequential ? 0 : 1), await Merge(first, third));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialMergeKeepsAnEarlierPatchsTilesetPictureWhenALaterPatchAddsASprite()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqtile-").FullName;
        try
        {
            var original = WriteTilesets(directory, "original.win", null, _ => { });
            var first = await PatchAsync(original, WriteTilesets(directory, "first.win", original, data =>
            {
                var ts = data.Backgrounds.ByName("ts_x");
                ts.GMS2OutputBorderX = 3;
                ts.Texture.SourceX = 8;
            }));
            var secondWin = Path.Combine(directory, "second.win");
            using (var data = Read(original))
            {
                var sprite = (GameMakerSprite)NewResource(data, "Sprites");
                sprite.Name = data.Strings.MakeString("spr_extra");
                sprite.Textures.Add(new GameMakerSprite.TextureEntry { Texture = data.TexturePageItems[0] });
                data.Sprites.Add(sprite);
                Write(secondWin, data);
            }
            var second = await PatchAsync(original, secondWin);
            var output = Path.Combine(directory, "out.win");
            var merged = await MergeService.MergePatchesAsync(original, [first, second], new MergeOptions { ApplyPath = output, UseSequentialMerge = true }, TestContext.Current.CancellationToken);
            Assert.True(merged.Success, merged.Error);
            using var result = Read(output);
            Assert.Equal("ts_x:32 ts_y:21", TilesetMarks(result, directory));
            Assert.NotNull(result.Sprites.ByName("spr_extra"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SpriteWithZeroCollisionMasksAndNegativeBoundingBoxReadsAndWrites()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-zeromask-").FullName;
        try
        {
            var path = Path.Combine(directory, "zero_mask.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                var sprite = new GameMakerSprite
                {
                    Name = data.Strings.MakeString("spr_inverted_bbox"),
                    Width = 16,
                    Height = 16,
                    MarginLeft = 10,
                    MarginRight = 0,
                    MarginTop = 10,
                    MarginBottom = 0
                };
                sprite.CollisionMasks.Clear();
                data.Sprites.Add(sprite);
                Write(path, data);
            }
            using var loaded = Read(path);
            var roundTripped = loaded.Sprites.ByName("spr_inverted_bbox");
            Assert.NotNull(roundTripped);
            Assert.Empty(roundTripped.CollisionMasks);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task APatchCarriesOnlyTheTilesetsThatChanged()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-tilecarry-").FullName;
        try
        {
            var original = WriteTilesets(directory, "original.win", null, _ => { });
            var patch = PatchFileSystem.LoadFromZip(await PatchAsync(original, WriteTilesets(directory, "modified.win", original, data => data.Backgrounds.ByName("ts_y").GMS2TileIds[0].ID = 1)));
            Assert.DoesNotContain(patch.GetAllFilePaths(), path => path.Contains("EmbeddedTextures", StringComparison.Ordinal));
            Assert.Equal(["Tilesets/ts_y.json", "Tilesets/ts_y.png"], patch.GetAllFilePaths().Where(path => path.StartsWith("Tilesets/", StringComparison.Ordinal)).Order());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static IList ListOf(GameMakerData data, string type) => type switch
    {
        "Tilesets" or "Backgrounds" => (IList)data.Backgrounds,
        _ => (IList)typeof(GameMakerData).GetProperty(type)!.GetValue(data)!
    };

    [Theory]
    [MemberData(nameof(TypesNamedByFolder))]
    public async Task TwoResourcesOfOneNameStayApartThroughExportAndApply(string type)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-dupname-").FullName;
        try
        {
            List<int> Marks(GameMakerData data) => [.. ListOf(data, type).OfType<GameMakerNamedResource>().Where(r => r.Name?.Content == "res_dup").Select(MarkOf)];
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                foreach (var mark in new[] { 1, 2 })
                {
                    var resource = NewResource(data, type);
                    resource.Name = data.Strings.MakeString("res_dup");
                    SetMark(data, resource, mark);
                    ListOf(data, type).Add(resource);
                }
                Write(original, data);
            }
            // Only the first of the two changes
            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                SetMark(data, ListOf(data, type).OfType<GameMakerNamedResource>().First(r => r.Name?.Content == "res_dup"), 3);
                Assert.Equal([3, 2], Marks(data));
                Write(modified, data);
            }

            var exported = Path.Combine(directory, "export");
            using (var data = Read(modified))
                ResourceExportService.ExportTypes(data, exported, modified, [type], TestContext.Current.CancellationToken);
            using (var data = Read(original))
            {
                Assert.True(ResourceImportService.Import(type, data, Path.Combine(exported, type), TestContext.Current.CancellationToken));
                Assert.Equal([3, 2], Marks(data));
            }

            var patch = Path.Combine(directory, "dup.g3mpatch");
            var created = await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var result = Read(output);
            Assert.Equal([3, 2], Marks(result));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // The patch adds a second sprite of a name the target has once; both have frames of their own size
    [Fact]
    public async Task APatchThatAddsASecondSpriteOfANameKeepsBothFrames()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-dupframe-").FullName;
        try
        {
            static void AddSprite(GameMakerData data, ushort sourceX, ushort size)
            {
                var item = new GameMakerTexturePageItem { TexturePage = data.EmbeddedTextures[0], SourceX = sourceX, SourceWidth = size, SourceHeight = size, TargetWidth = size, TargetHeight = size, BoundingWidth = size, BoundingHeight = size };
                data.TexturePageItems.Add(item);
                var sprite = new GameMakerSprite { Name = data.Strings.MakeString("spr_dup"), Width = size, Height = size };
                sprite.Textures.Add(new GameMakerSprite.TextureEntry { Texture = item });
                data.Sprites.Add(sprite);
            }
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(16, 16).ConvertToPng() }, TextureWidth = 16, TextureHeight = 16 });
                AddSprite(data, 0, 2);
                Write(original, data);
            }
            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                AddSprite(data, 4, 5);
                Write(modified, data);
            }
            var patch = Path.Combine(directory, "dup.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var result = Read(output);
            Assert.Equal([(2u, 2), (5u, 5)], result.Sprites.Where(s => s.Name.Content == "spr_dup").Select(s => (s.Width, (int)Assert.Single(s.Textures).Texture.SourceWidth)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TwoSameNamedSpritesKeepTheirOwnSizesThroughExportAndApply()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-dupsprite-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.Sprites.Add(new GameMakerSprite { Name = data.Strings.MakeString("spr_dup"), Width = 1, Height = 1 });
                data.Sprites.Add(new GameMakerSprite { Name = data.Strings.MakeString("spr_dup"), Width = 2, Height = 2 });
                Write(original, data);
            }
            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                var duplicates = data.Sprites.Where(s => s.Name.Content == "spr_dup").ToList();
                duplicates[0].Width = 5;
                duplicates[1].Width = 7;
                Write(modified, data);
            }

            var exported = Path.Combine(directory, "export");
            using (var data = Read(modified))
                ResourceExportService.ExportSprites(data, exported);
            using (var data = Read(original))
            {
                Assert.True(ResourceImportService.Import("Sprites", data, Path.Combine(exported, "Sprites"), TestContext.Current.CancellationToken));
                Assert.Equal([5u, 7u], data.Sprites.Where(s => s.Name.Content == "spr_dup").Select(s => s.Width));
            }

            var patch = Path.Combine(directory, "dup.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var result = Read(output);
            Assert.Equal([5u, 7u], result.Sprites.Where(s => s.Name.Content == "spr_dup").Select(s => s.Width));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ATagOfTheSecondOfTwoSameNamedSpritesStaysOnItAfterAnEarlierPatchAddedASpriteBeforeThem()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-duptagseq-").FullName;
        try
        {
            const int spriteTagType = 1 << 24;
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.Sprites.Add(new GameMakerSprite { Name = data.Strings.MakeString("spr_dup"), Width = 1, Height = 1 });
                data.Sprites.Add(new GameMakerSprite { Name = data.Strings.MakeString("spr_dup"), Width = 2, Height = 2 });
                data.Tags.AssetTags[spriteTagType | 0] = [data.Strings.MakeString("first")];
                data.Tags.AssetTags[spriteTagType | 1] = [data.Strings.MakeString("second")];
                Write(original, data);
            }
            var firstMod = Path.Combine(directory, "first.win");
            using (var data = Read(original))
            {
                data.Sprites.Insert(0, new GameMakerSprite { Name = data.Strings.MakeString("spr_added"), Width = 3, Height = 3 });
                var tags = data.Tags.AssetTags.ToList();
                data.Tags.AssetTags.Clear();
                foreach (var (id, list) in tags)
                    data.Tags.AssetTags[id + 1] = list;
                Write(firstMod, data);
            }
            var secondMod = Path.Combine(directory, "second.win");
            using (var data = Read(original))
            {
                data.Tags.AssetTags[spriteTagType | 1] = [data.Strings.MakeString("changed")];
                Write(secondMod, data);
            }
            var patches = new List<string>();
            foreach (var modified in new[] { firstMod, secondMod })
            {
                var patch = Path.ChangeExtension(modified, ".g3mpatch");
                Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
                patches.Add(patch);
            }
            var first = Path.Combine(directory, "seq1.win");
            var second = Path.Combine(directory, "seq2.win");
            Assert.True((await PatchService.ApplyPatchAsync(original, patches[0], first, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var applied = await PatchService.ApplyPatchAsync(first, patches[1], second, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(second);
            var duplicates = result.Sprites.Where(s => s.Name.Content == "spr_dup").Select(result.Sprites.IndexOf).ToList();
            Assert.Equal(["first", "changed"], duplicates.Select(index => Assert.Single(result.Tags.AssetTags[spriteTagType | index]).Content));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchKeepsAssetTagsOnTheirSpritesAfterSpriteInsertion()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "tags.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");
            var reportPath = Path.Combine(directory, "tags.md");
            const int spriteTagType = 1 << 24;

            using (var original = GameMakerData.CreateNew2026LTS())
            {
                original.Sprites.Add(new GameMakerSprite { Name = original.Strings.MakeString("spr_a"), Width = 1, Height = 1 });
                original.Sprites.Add(new GameMakerSprite { Name = original.Strings.MakeString("spr_b"), Width = 1, Height = 1 });
                original.Tags.AssetTags[spriteTagType | 1] = [original.Strings.MakeString("hero")];
                Write(originalPath, original);
            }
            using (var modified = Read(originalPath))
            {
                modified.Sprites.Insert(0, new GameMakerSprite { Name = modified.Strings.MakeString("spr_new"), Width = 1, Height = 1 });
                modified.Tags.AssetTags.Clear();
                modified.Tags.AssetTags[spriteTagType | 2] = [modified.Strings.MakeString("hero"), modified.Strings.MakeString("dark")];
                Write(modifiedPath, modified);
            }

            Assert.True((await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            var diff = await DiffService.CompareAsync(outputPath, modifiedPath, reportPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(diff.Success, diff.Error);
            Assert.True(diff.DifferenceCount == 0, await File.ReadAllTextAsync(reportPath, TestContext.Current.CancellationToken));
            using var output = Read(outputPath);
            var tagged = Assert.Single(output.Tags.AssetTags);
            Assert.Equal("spr_b", output.Sprites[tagged.Key & 0xFFFFFF].Name.Content);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchKeepsCodeLocalsCountsAndSharedVariableNames()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "locals.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");
            var reportPath = Path.Combine(directory, "locals.md");
            const string firstName = "gml_Object_obj_probe_Step_0";
            const string secondName = "gml_Object_obj_probe_Draw_0";

            using (var original = GameMakerData.CreateNew2026LTS())
            {
                CodeImportGroup group = new(original);
                group.QueueReplace(firstName, "var i = 1; x = i;");
                group.Import();
                Write(originalPath, original);
            }
            using (var modified = Read(originalPath))
            {
                CodeImportGroup group = new(modified);
                group.QueueReplace(firstName, "var i = 2; var j = i; x = j;");
                group.QueueReplace(secondName, "var i = 3; var k = i; y = k;");
                group.Import();
                Write(modifiedPath, modified);
            }

            var created = await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            var diff = await DiffService.CompareAsync(outputPath, modifiedPath, reportPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(diff.Success, diff.Error);
            Assert.True(diff.DifferenceCount == 0, await File.ReadAllTextAsync(reportPath, TestContext.Current.CancellationToken));

            using var expected = Read(modifiedPath);
            using var output = Read(outputPath);
            foreach (var name in new[] { firstName, secondName })
            {
                Assert.Equal(expected.Code.ByName(name).LocalsCount, output.Code.ByName(name).LocalsCount);
                Assert.Equal(expected.Code.ByName(name).ArgumentsCount, output.Code.ByName(name).ArgumentsCount);
            }
            Assert.Equal(expected.Strings.Count, output.Strings.Count);
            Assert.DoesNotContain(output.Strings.GroupBy(s => s.Content), g => g.Count() > 1);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchKeepsOneScriptForTopLevelScriptCodeNamedWithoutPrefix()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "script.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");

            // GMS1 data names the script of the top-level code gml_Script_probe just probe
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                var code = GameMakerCode.CreateEmptyEntry(original, "gml_Script_probe");
                original.Scripts.Add(new GameMakerScript { Name = original.Strings.MakeString("probe"), Code = code });
                Write(originalPath, original);
            }
            using (var modified = Read(originalPath))
            {
                CodeImportGroup group = new(modified);
                group.QueueReplace(modified.Code.ByName("gml_Script_probe"), "return 2;");
                group.Import();
                Write(modifiedPath, modified);
            }

            var created = await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var output = Read(outputPath);
            var script = Assert.Single(output.Scripts, s => s.Code?.Name?.Content == "gml_Script_probe");
            Assert.Equal("probe", script.Name.Content);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void MissingScriptNameForCodeAcceptsBothScriptNameSpellings()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        var root = GameMakerCode.CreateEmptyEntry(data, "gml_Script_probe");
        var child = GameMakerCode.CreateEmptyEntry(data, "gml_Script_inner");
        child.ParentEntry = GameMakerCode.CreateEmptyEntry(data, "gml_GlobalScript_inner");

        Assert.Null(PatchService.MissingScriptNameForCode(root, ["probe"]));
        Assert.Null(PatchService.MissingScriptNameForCode(root, ["gml_Script_probe"]));
        Assert.Equal("probe", PatchService.MissingScriptNameForCode(root, []));
        Assert.Equal("gml_Script_inner", PatchService.MissingScriptNameForCode(child, ["inner"]));
        Assert.Null(PatchService.MissingScriptNameForCode(child, ["gml_Script_inner"]));
    }

    [Fact]
    public async Task ApplyPatchDeletesRoomFromRoomOrderAndShiftsCollisionTargets()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "deletions.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");

            using (var original = GameMakerData.CreateNew2026LTS())
            {
                foreach (var name in new[] { "room_a", "room_b" })
                {
                    var room = new GameMakerRoom { Name = original.Strings.MakeString(name) };
                    original.Rooms.Add(room);
                    original.GeneralInfo.RoomOrder.Add(new GameMakerResourceById<GameMakerRoom, GameMakerChunkROOM> { Resource = room });
                }
                foreach (var name in new[] { "obj_gone", "obj_target", "obj_hitter" })
                    original.GameObjects.Add(new GameMakerGameObject { Name = original.Strings.MakeString(name) });
                CodeImportGroup group = new(original);
                group.QueueReplace("gml_Object_obj_hitter_Collision_obj_target", "x = 1;");
                group.Import();
                Write(originalPath, original);
            }
            using (var modified = Read(originalPath))
            {
                var roomA = modified.Rooms.ByName("room_a");
                modified.GeneralInfo.RoomOrder.Remove(modified.GeneralInfo.RoomOrder.First(r => r.Resource == roomA));
                modified.Rooms.Remove(roomA);
                modified.GameObjects.Remove(modified.GameObjects.ByName("obj_gone"));
                foreach (var evt in modified.GameObjects.ByName("obj_hitter").Events[4])
                    evt.EventSubtype--;
                Write(modifiedPath, modified);
            }

            var created = await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var output = Read(outputPath);
            Assert.Null(output.Rooms.ByName("room_a"));
            Assert.Equal(["room_b"], output.GeneralInfo.RoomOrder.Select(r => r.Resource.Name.Content));
            Assert.Null(output.GameObjects.ByName("obj_gone"));
            var collision = Assert.Single(output.GameObjects.ByName("obj_hitter").Events[4]);
            Assert.Same(output.GameObjects.ByName("obj_target"), output.GameObjects[(int)collision.EventSubtype]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchImportsScriptWhoseNameContainsCollision()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "collision-name.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");
            const string name = "gml_Script_check_Collision_box";

            using (var original = GameMakerData.CreateNew2026LTS())
                Write(originalPath, original);
            using (var modified = Read(originalPath))
            {
                CodeImportGroup group = new(modified);
                group.QueueReplace(name, "return 7;");
                group.Import();
                Write(modifiedPath, modified);
            }

            var created = await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var output = Read(outputPath);
            Assert.NotNull(output.Code.ByName(name));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchPreservesNewCodeEntryWithHashedArchiveKey()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "longcode.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");
            var longName = "gml_Script_" + new string('a', 95);
            Assert.NotEqual(longName, ResourceExportService.SafeName(longName));

            using (var original = GameMakerData.CreateNew2026LTS())
                Write(originalPath, original);
            using (var modified = Read(originalPath))
            {
                CodeImportGroup group = new(modified);
                group.QueueReplace(longName, "return 42;");
                group.Import();
                Write(modifiedPath, modified);
            }

            var created = await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            using var output = Read(outputPath);
            Assert.NotNull(output.Code.ByName(longName));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchCountsAssetReorderExceptionsAsFailures()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "badreorder.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");

            using (var original = GameMakerData.CreateNew2026LTS())
            {
                original.GameObjects.Add(new GameMakerGameObject { Name = original.Strings.MakeString("obj_a") });
                original.Rooms.Add(new GameMakerRoom { Name = original.Strings.MakeString("room_extra") });
                Write(originalPath, original);
            }

            using (var modified = Read(originalPath))
            {
                modified.Rooms.ByName("room_extra").Width = 900;
                Write(modifiedPath, modified);
            }

            Assert.True((await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);

            using (var archive = ZipFile.Open(patchPath, ZipArchiveMode.Update))
            {
                archive.GetEntry("Helpers/asset_order.txt")?.Delete();
                using (var aoWriter = new StreamWriter(archive.CreateEntry("Helpers/asset_order.txt").Open(), Encoding.UTF8))
                    aoWriter.Write("@@rooms@@\nroom_extra\nroom0\n@@counts@@\nrooms=2\n");
                archive.GetEntry("Helpers/object_events.json")?.Delete();
                using (var oeWriter = new StreamWriter(archive.CreateEntry("Helpers/object_events.json").Open(), Encoding.UTF8))
                    oeWriter.Write("""{"obj_a":[{"t":"invalid-int","s":0}]}""");
            }

            var result = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result.Success);
            Assert.True(result.FailedCount > 0);
            Assert.False(File.Exists(outputPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchFailsWhenCollisionOrObjectCodeEntryCannotBeQueued()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var patchPath = Path.Combine(directory, "unresolved_collision.g3mpatch");
            const string unresolvedName = "gml_Object_obj_missing_Collision_obj_ghost";
            const string validName = "gml_Script_scr_ok";

            using (var archive = ZipFile.Open(patchPath, ZipArchiveMode.Create))
            {
                var manifest = new G3MPatchManifest
                {
                    Resources = new Dictionary<string, ResourceTypeChanges>
                    {
                        ["CodeEntries"] = new ResourceTypeChanges
                        {
                            New =
                            [
                                new ResourceChange { Name = validName },
                                new ResourceChange { Name = unresolvedName }
                            ]
                        }
                    }
                };
                using (var writer = new StreamWriter(archive.CreateEntry("g3mpatch.json").Open(), Encoding.UTF8))
                    writer.Write(JsonSerializer.Serialize(manifest));
                using (var validWriter = new StreamWriter(archive.CreateEntry($"CodeEntries/{validName}/{validName}.gml").Open(), Encoding.UTF8))
                    validWriter.Write("var ok = 1;");
                using (var badWriter = new StreamWriter(archive.CreateEntry($"CodeEntries/{unresolvedName}/{unresolvedName}.gml").Open(), Encoding.UTF8))
                    badWriter.Write("var bad = 1;");
                using (var vfWriter = new StreamWriter(archive.CreateEntry("Helpers/variables_functions.json").Open(), Encoding.UTF8))
                {
                    vfWriter.Write(JsonSerializer.Serialize(new
                    {
                        completeCodeEntries = false,
                        codeEntries = new[]
                        {
                            new { key = validName, name = validName, occurrence = 1 },
                            new { key = unresolvedName, name = unresolvedName, occurrence = 1 }
                        }
                    }));
                }
            }

            using var data = GameMakerData.CreateNew2026LTS();
            var result = await PatchService.ApplyPatchAsync(data, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result.Success);
            Assert.True(result.FailedCount > 0);
            Assert.Contains(result.Warnings, w => w.Contains(unresolvedName, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyPatchDoesNotRunXdeltaFallbackWhenDisabled()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var patchPath = Path.Combine(directory, "failing.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");

            using (var data = GameMakerData.CreateNew2026LTS())
                Write(originalPath, data);

            using (var archive = ZipFile.Open(patchPath, ZipArchiveMode.Create))
            {
                var manifest = new G3MPatchManifest
                {
                    Resources = new Dictionary<string, ResourceTypeChanges>
                    {
                        ["Rooms"] = new ResourceTypeChanges { Changed = [new ResourceChange { Name = "room0" }] },
                        ["UnsupportedType"] = new ResourceTypeChanges { Deleted = ["missing"] }
                    }
                };
                using (var writer = new StreamWriter(archive.CreateEntry("g3mpatch.json").Open(), Encoding.UTF8))
                    writer.Write(JsonSerializer.Serialize(manifest));
                using (var roomWriter = new StreamWriter(archive.CreateEntry("Rooms/room0/room.json").Open(), Encoding.UTF8))
                    roomWriter.Write("{invalid-room-json");
                using (var xdeltaWriter = new StreamWriter(archive.CreateEntry("Xdelta/fallback.xdelta").Open(), Encoding.UTF8))
                    xdeltaWriter.Write("fallback");
            }

            var sentinelExe = Path.Combine(directory, "sentinel-xdelta-exe");
            using (XDeltaService.UseExecutable(sentinelExe))
            {
                using (LogService.CollectWarnings(out var disabledWarnings))
                {
                    var disabledResult = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, allowXdeltaFallback: false, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
                    Assert.False(disabledResult.Success);
                    Assert.DoesNotContain(disabledWarnings, w => w.Contains(sentinelExe, StringComparison.Ordinal) || w.Contains("Xdelta fallback", StringComparison.Ordinal));
                }

                using (LogService.CollectWarnings(out var enabledWarnings))
                {
                    var enabledResult = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, allowXdeltaFallback: true, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
                    Assert.False(enabledResult.Success);
#if MOBILE
                    Assert.Contains(enabledWarnings, w => w.Contains("Xdelta fallback failed", StringComparison.Ordinal));
#else
                    Assert.Contains(enabledWarnings, w => w.Contains(sentinelExe, StringComparison.Ordinal));
#endif
                }
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task EmptyEventsOfAnObjectWhoseCodeChangesSurviveAPatch()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "change.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");
            using (var original = GameMakerData.CreateNew2026LTS())
            {
                var actor = new GameMakerGameObject { Name = original.Strings.MakeString("obj_actor") };
                var wall = new GameMakerGameObject { Name = original.Strings.MakeString("obj_wall") };
                original.GameObjects.Add(actor);
                original.GameObjects.Add(wall);
                var emptyDraw = new GameMakerGameObject.Event { EventSubtype = 0 };
                emptyDraw.Actions.Add(new GameMakerGameObject.EventAction());
                actor.Events[8].Add(emptyDraw);
                var emptyCollision = new GameMakerGameObject.Event { EventSubtype = (uint)original.GameObjects.IndexOf(wall) };
                emptyCollision.Actions.Add(new GameMakerGameObject.EventAction());
                actor.Events[4].Add(emptyCollision);
                var group = new CodeImportGroup(original);
                group.QueueReplace("gml_Object_obj_actor_Step_0", "x += 1;");
                Assert.True(group.Import().Successful);
                Write(originalPath, original);
            }
            using (var modified = Read(originalPath))
            {
                var group = new CodeImportGroup(modified);
                group.QueueReplace("gml_Object_obj_actor_Step_0", "x += 2;");
                Assert.True(group.Import().Successful);
                Write(modifiedPath, modified);
            }

            Assert.True((await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var output = Read(outputPath);
            var outActor = output.GameObjects.ByName("obj_actor");
            Assert.Single(outActor.Events[8]);
            var collision = Assert.Single(outActor.Events[4]);
            Assert.Equal((uint)output.GameObjects.IndexOf(output.GameObjects.ByName("obj_wall")), collision.EventSubtype);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ValidateWithAnotherDataFileWarnsInPlainWords()
    {
        var directory = Directory.CreateTempSubdirectory("G3MLibTests-").FullName;
        try
        {
            var originalPath = Path.Combine(directory, "original.win");
            var otherPath = Path.Combine(directory, "other.win");
            var patchPath = Path.Combine(directory, "change.g3mpatch");
            using (var original = GameMakerData.CreateNew2026LTS())
                Write(originalPath, original);
            using (var other = GameMakerData.CreateNew2026LTS())
            {
                other.GeneralInfo.LastObj = 123;
                Write(otherPath, other);
            }
            Assert.True((await PatchService.CreatePatchAsync(originalPath, otherPath, patchPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
            List<ModdingLogMessage> messages = [];
            using (LogService.BeginScope(messages.Add, null))
                Assert.True((await PatchService.ValidatePatchAsync(patchPath, otherPath, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var warning = Assert.Single(messages, message => message.Level == ModdingLogLevel.Warning);
            Assert.Equal("This data file is not the original the patch was made from, so the patch may not apply.", warning.Message);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(new byte[0], "empty or too short")]
    [InlineData(new byte[] { 0x50, 0x4B, 3, 4, 0, 0, 0, 0, 0, 0 }, "zip archive")]
    [InlineData(new byte[] { 0xD6, 0xC3, 0xC4, 0, 0, 0, 0, 0, 0, 0 }, "xdelta patch")]
    [InlineData(new byte[] { 0x4D, 0x5A, 0x90, 0, 0, 0, 0, 0, 0, 0 }, "is a program")]
    [InlineData(new byte[] { 0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 2, 0, 0 }, "is a program")]
    [InlineData(new byte[] { 0x3F, 0x3F, 0x3F, 0x3F, 0, 0, 0, 0, 0, 0 }, "does not start with a FORM chunk")]
    public void ReadingAFileWithoutFormSaysWhatTheFileIs(byte[] bytes, string expected)
    {
        using MemoryStream stream = new(bytes);
        var exception = Assert.Throws<IOException>(() => GameMakerIO.Read(stream));
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        Assert.Contains("data.win", exception.Message, StringComparison.Ordinal);
        stream.Position = 0;
        exception = Assert.Throws<IOException>(() => ChunkDigests.Compute(stream, token: TestContext.Current.CancellationToken));
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadingACutShortDataFileSaysItIsDamaged()
    {
        using MemoryStream stream = new([0x46, 0x4F, 0x52, 0x4D, 0xFF, 0, 0, 0, 0, 0]);
        Assert.Equal(DataFileErrors.Truncated, Assert.Throws<IOException>(() => GameMakerIO.Read(stream)).Message);
    }

    // A YYC build has no CODE, VARI or FUNC chunk.
    [Fact]
    public async Task APatchWithoutCodeAppliesToATargetWithoutACodeChunk()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-yyc-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.FORM.Chunks.Remove("CODE");
                data.FORM.Chunks.Remove("VARI");
                data.FORM.Chunks.Remove("FUNC");
                Write(original, data);
            }

            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                Assert.Null(data.Code);
                data.Scripts.Add(new GameMakerScript { Name = data.Strings.MakeString("scr_new") });
                Write(modified, data);
            }

            var patch = Path.Combine(directory, "script.g3mpatch");
            var created = await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            var output = Path.Combine(directory, "applied.win");
            var result = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);

            using var applied = Read(output);
            Assert.Equal("scr_new", Assert.Single(applied.Scripts).Name.Content);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // A YYC build: no CODE, VARI or FUNC chunk
    private static string WriteFileWithoutCode(string directory, string name, Action<GameMakerData>? change = null, string? from = null)
    {
        var path = Path.Combine(directory, name);
        using var data = from == null ? GameMakerData.CreateNew2026LTS() : Read(from);
        if (from == null)
        {
            foreach (var chunk in new[] { "CODE", "VARI", "FUNC" })
                data.FORM.Chunks.Remove(chunk);
            AddPage(data);
            data.Scripts.Add(new GameMakerScript { Name = data.Strings.MakeString("scr_old") });
            data.GameObjects.Add(new GameMakerGameObject { Name = data.Strings.MakeString("obj_old") });
            AddEvent(data, data.GameObjects[0], "act_old");
        }
        change?.Invoke(data);
        Write(path, data);
        return path;
    }

    private static void AddEvent(GameMakerData data, GameMakerGameObject gameObject, string action)
    {
        var newEvent = new GameMakerGameObject.Event { EventSubtype = 0 };
        newEvent.Actions.Add(new GameMakerGameObject.EventAction { ActionName = data.Strings.MakeString(action) });
        gameObject.Events[(int)EventType.Create].Add(newEvent);
    }

    private static void ChangeEveryType(GameMakerData data)
    {
        foreach (var type in new[] { "Tilesets", "Fonts", "Paths", "Sounds", "Timelines", "Shaders", "AnimationCurves", "Sequences", "ParticleSystems", "Extensions", "AudioGroups", "FilterEffects" })
        {
            var resource = NewResource(data, type);
            resource.Name = data.Strings.MakeString(type + "_new");
            SetMark(data, resource, 2);
            ListOf(data, type).Add(resource);
        }
        var moment = new GameMakerTimeline.GameMakerTimelineMoment { Step = 9, Event = [new GameMakerGameObject.EventAction { ActionName = data.Strings.MakeString("act_moment") }] };
        data.Timelines[^1].Moments.Add(moment);
        data.Sprites.Add(new GameMakerSprite { Name = data.Strings.MakeString("spr_new"), Width = 4, Height = 4 });
        data.Sprites[^1].Textures.Add(new GameMakerSprite.TextureEntry { Texture = data.TexturePageItems[0] });
        data.Scripts.Add(new GameMakerScript { Name = data.Strings.MakeString("scr_new") });
        data.Scripts.Remove(data.Scripts.ByName("scr_old"));
        var gameObject = new GameMakerGameObject { Name = data.Strings.MakeString("obj_new"), Sprite = data.Sprites[^1] };
        data.GameObjects.Insert(0, gameObject);
        AddEvent(data, gameObject, "act_new");
        AddEvent(data, data.GameObjects.ByName("obj_old"), "act_added");
        data.Rooms[0].Width = 640;
    }

    private static void AssertEveryTypeChanged(GameMakerData data)
    {
        Assert.Null(data.Code);
        Assert.Equal(640u, data.Rooms[0].Width);
        Assert.Null(data.Scripts.ByName("scr_old"));
        Assert.NotNull(data.Scripts.ByName("scr_new"));
        Assert.Equal("spr_new", data.GameObjects.ByName("obj_new").Sprite.Name.Content);
        Assert.Contains(data.GameObjects.ByName("obj_new").Events[(int)EventType.Create], e => e.Actions[0].ActionName?.Content == "act_new");
        Assert.Contains(data.Timelines.ByName("Timelines_new").Moments, m => m.Step == 9);
        foreach (var type in new[] { "Tilesets", "Fonts", "Paths", "Sounds", "Shaders", "AnimationCurves", "Sequences", "ParticleSystems", "Extensions", "AudioGroups", "FilterEffects" })
            Assert.Contains(ListOf(data, type).OfType<GameMakerNamedResource>(), r => r.Name?.Content == type + "_new");
    }

    private static async Task<string> PatchWithoutCodeAsync(string original, string modified)
    {
        var patch = Path.ChangeExtension(modified, ".g3mpatch");
        var created = await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        return patch;
    }

    [Fact]
    public async Task APatchOfEveryTypeIsCreatedAndAppliedWithoutACodeChunk()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-yyc-").FullName;
        try
        {
            var original = WriteFileWithoutCode(directory, "original.win");
            var modified = WriteFileWithoutCode(directory, "modified.win", ChangeEveryType, original);
            var patch = await PatchWithoutCodeAsync(original, modified);
            using (var archive = ZipFile.OpenRead(patch))
                Assert.NotNull(archive.GetEntry("FilterEffects/FilterEffects_new/FilterEffects_new.json"));

            var output = Path.Combine(directory, "applied.win");
            var result = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);
            using var applied = Read(output);
            AssertEveryTypeChanged(applied);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PatchesOfEveryTypeMergeWithoutACodeChunk(bool codeMerge, bool sequential)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-yyc-").FullName;
        try
        {
            var original = WriteFileWithoutCode(directory, "original.win");
            List<string> patches =
            [
                await PatchWithoutCodeAsync(original, WriteFileWithoutCode(directory, "first.win", ChangeEveryType, original)),
                await PatchWithoutCodeAsync(original, WriteFileWithoutCode(directory, "second.win", data =>
                {
                    data.GameObjects.Add(new GameMakerGameObject { Name = data.Strings.MakeString("obj_second") });
                    AddEvent(data, data.GameObjects[^1], "act_second");
                }, original))
            ];
            var output = Path.Combine(directory, "merged.win");
            var merged = await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output, OutputPath = Path.Combine(directory, "merged.g3mpatch"), UsePropertyMerge = !sequential, UseCodeMerge = codeMerge, UseSequentialMerge = sequential }, TestContext.Current.CancellationToken);
            Assert.True(merged.Success, merged.Error);
            using var data = Read(output);
            AssertEveryTypeChanged(data);
            Assert.NotNull(data.GameObjects.ByName("obj_second"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FilesWithoutACodeChunkAreCompared()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-yyc-").FullName;
        try
        {
            var original = WriteFileWithoutCode(directory, "original.win");
            var modified = WriteFileWithoutCode(directory, "modified.win", ChangeEveryType, original);
            foreach (var mode in Enum.GetValues<DiffReportMode>())
            {
                var report = Path.Combine(directory, mode + ".md");
                var compared = await DiffService.CompareAsync(original, modified, report, mode, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(compared.Success, compared.Error);
                Assert.Contains("obj_new", await File.ReadAllTextAsync(report, TestContext.Current.CancellationToken), StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EveryTypeIsExportedAndImportedWithoutACodeChunk()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-yyc-").FullName;
        try
        {
            var original = WriteFileWithoutCode(directory, "original.win");
            var modified = WriteFileWithoutCode(directory, "modified.win", ChangeEveryType, original);
            var exported = Path.Combine(directory, "export");
            string[] types = ["Tilesets", "Fonts", "Paths", "Sounds", "Timelines", "Shaders", "AnimationCurves", "Sequences", "ParticleSystems", "Extensions", "AudioGroups", "FilterEffects", "Sprites", "Scripts", "GameObjects", "Rooms", "GeneralInfo", "CodeEntries"];
            using (var data = Read(modified))
            {
                ResourceExportService.ExportTypes(data, exported, modified, types, TestContext.Current.CancellationToken);
                ResourceExportService.ExportAssetOrder(data, Path.Combine(exported, "Helpers"));
            }
            using var target = Read(original);
            foreach (var type in types.Where(type => Directory.Exists(Path.Combine(exported, type))))
                Assert.True(ResourceImportService.Import(type, target, Path.Combine(exported, type), TestContext.Current.CancellationToken), type);
            target.Scripts.Remove(target.Scripts.ByName("scr_old"));
            AssertEveryTypeChanged(target);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ACodePatchOnATargetWithoutACodeChunkFailsWithTheReason()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-yyc-").FullName;
        try
        {
            var original = Path.Combine(directory, "vm.win");
            using (var data = GameMakerData.CreateNew2026LTS())
                Write(original, data);
            var modified = Path.Combine(directory, "vm_mod.win");
            using (var data = Read(original))
            {
                var group = new CodeImportGroup(data);
                group.QueueReplace("gml_GlobalScript_scr_a", "global.a = 1;");
                group.Import();
                Write(modified, data);
            }
            var patch = await PatchWithoutCodeAsync(original, modified);
            var target = WriteFileWithoutCode(directory, "original.win");
            var result = await PatchService.ApplyPatchAsync(target, patch, Path.Combine(directory, "out.win"), verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result.Success);
            Assert.Contains(result.Warnings.Append(result.Error), message => message?.Contains("no code", StringComparison.Ordinal) == true);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task APatchThatDeletesCodeAppliesToATargetWithoutACodeChunk()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-yyc-").FullName;
        try
        {
            var original = Path.Combine(directory, "vm.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                var group = new CodeImportGroup(data);
                group.QueueReplace("gml_Script_gone", "return 1;");
                group.Import();
                Write(original, data);
            }
            var modified = Path.Combine(directory, "vm_mod.win");
            using (var data = Read(original))
            {
                Assert.True(PatchService.DeleteResource(data, "CodeEntries", "gml_Script_gone"));
                data.Rooms[0].Width = 640;
                Write(modified, data);
            }
            var patch = await PatchWithoutCodeAsync(original, modified);
            var target = WriteFileWithoutCode(directory, "original.win");
            var output = Path.Combine(directory, "out.win");
            var result = await PatchService.ApplyPatchAsync(target, patch, output, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);
            using var applied = Read(output);
            Assert.Equal(640u, applied.Rooms[0].Width);

            using var withoutCode = Read(target);
            Assert.False(PatchService.DeleteResource(withoutCode, "CodeEntries", "gml_Script_gone"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ARoomSoundAndObjectPatchAppliesToATargetWithoutACodeChunk()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-yyc-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.FORM.Chunks.Remove("CODE");
                data.FORM.Chunks.Remove("VARI");
                data.FORM.Chunks.Remove("FUNC");
                Write(original, data);
            }

            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                data.Rooms[0].Width = 640;
                data.GameObjects.Add(new GameMakerGameObject { Name = data.Strings.MakeString("obj_new") });
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_new"), Type = data.Strings.MakeString(".ogg"), File = data.Strings.MakeString("snd_new.ogg"), AudioID = -1, Flags = GameMakerSound.AudioEntryFlags.Regular });
                Write(modified, data);
            }

            var patch = Path.Combine(directory, "room.g3mpatch");
            var created = await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);
            var output = Path.Combine(directory, "applied.win");
            var result = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);

            using var applied = Read(output);
            Assert.Equal(640u, applied.Rooms[0].Width);
            Assert.NotNull(applied.GameObjects.ByName("obj_new"));
            Assert.Equal("snd_new", Assert.Single(applied.Sounds).Name.Content);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Write(string path, GameMakerData data)
    {
        using var stream = File.Create(path);
        GameMakerIO.Write(stream, data);
    }
}

[CollectionDefinition("WorkingDirectoryHelpersIsolation", DisableParallelization = true)]
public sealed class WorkingDirectoryHelpersIsolationCollection;

[Collection("WorkingDirectoryHelpersIsolation")]
public sealed class PatchHelperIsolationTests
{
    [Fact]
    public async Task ApplyPatchUsesCapturedHelpersInsteadOfWorkingDirectoryFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var cwdHelpersDir = Path.Combine(Environment.CurrentDirectory, "Helpers");
        var createdHelpersDir = !Directory.Exists(cwdHelpersDir);
        var poisonEventsPath = Path.Combine(cwdHelpersDir, "object_events.json");
        var poisonVfPath = Path.Combine(cwdHelpersDir, "variables_functions.json");
        var hadEvents = File.Exists(poisonEventsPath);
        var hadVf = File.Exists(poisonVfPath);
        try
        {
            Directory.CreateDirectory(cwdHelpersDir);
            if (!hadEvents)
                await File.WriteAllTextAsync(poisonEventsPath, "{invalid-disk-object-events", TestContext.Current.CancellationToken);
            if (!hadVf)
                await File.WriteAllTextAsync(poisonVfPath, "{invalid-disk-variables-functions", TestContext.Current.CancellationToken);

            var originalPath = Path.Combine(directory, "original.win");
            var modifiedPath = Path.Combine(directory, "modified.win");
            var patchPath = Path.Combine(directory, "helpers.g3mpatch");
            var outputPath = Path.Combine(directory, "output.win");

            using (var original = GameMakerData.CreateNew2026LTS())
            {
                original.Sprites.Add(new GameMakerSprite { Name = original.Strings.MakeString("spr_tracked"), Width = 4, Height = 4 });
                var actor = new GameMakerGameObject { Name = original.Strings.MakeString("obj_actor") };
                var target = new GameMakerGameObject { Name = original.Strings.MakeString("obj_target") };
                original.GameObjects.Add(actor);
                original.GameObjects.Add(target);
                var targetIdx = (uint)original.GameObjects.IndexOf(target);
                var collCode = GameMakerCode.CreateEmptyEntry(original, "gml_Object_obj_actor_Collision_0");
                var collEvt = new GameMakerGameObject.Event { EventSubtype = targetIdx };
                collEvt.Actions.Add(new GameMakerGameObject.EventAction { CodeId = collCode });
                actor.Events[4].Add(collEvt);
                var group = new CodeImportGroup(original);
                group.QueueReplace(collCode, "sprite_index = spr_tracked;");
                Assert.True(group.Import().Successful);
                using var s1 = File.Create(originalPath);
                GameMakerIO.Write(s1, original);
            }

            using (var sRead = File.OpenRead(originalPath))
            using (var modified = GameMakerIO.Read(sRead))
            {
                modified.Sprites.Insert(0, new GameMakerSprite { Name = modified.Strings.MakeString("spr_first"), Width = 4, Height = 4 });
                modified.GameObjects.Insert(0, new GameMakerGameObject { Name = modified.Strings.MakeString("obj_inserted") });
                var newTargetIdx = (uint)modified.GameObjects.IndexOf(modified.GameObjects.ByName("obj_target"));
                modified.GameObjects.ByName("obj_actor").Events[4][0].EventSubtype = newTargetIdx;
                var recompileGroup = new CodeImportGroup(modified);
                recompileGroup.QueueReplace("gml_Object_obj_target_Create_0", "var v = 1;");
                Assert.True(recompileGroup.Import().Successful);
                using var s2 = File.Create(modifiedPath);
                GameMakerIO.Write(s2, modified);
            }

            var created = await PatchService.CreatePatchAsync(originalPath, modifiedPath, patchPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(created.Success, created.Error);

            var applied = await PatchService.ApplyPatchAsync(originalPath, patchPath, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var outStream = File.OpenRead(outputPath);
            using var output = GameMakerIO.Read(outStream);
            var expectedTargetIndex = (uint)output.GameObjects.IndexOf(output.GameObjects.ByName("obj_target"));
            Assert.Equal(expectedTargetIndex, output.GameObjects.ByName("obj_actor").Events[4][0].EventSubtype);
        }
        finally
        {
            if (!hadEvents && File.Exists(poisonEventsPath))
                File.Delete(poisonEventsPath);
            if (!hadVf && File.Exists(poisonVfPath))
                File.Delete(poisonVfPath);
            if (createdHelpersDir && Directory.Exists(cwdHelpersDir) && Directory.GetFileSystemEntries(cwdHelpersDir).Length == 0)
                Directory.Delete(cwdHelpersDir);
            Directory.Delete(directory, recursive: true);
        }
    }
}
