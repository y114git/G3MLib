using System.Globalization;
using System.IO.Compression;
using G3MLib.DataFile;
using G3MLib.DataFile.Compiler;
using G3MLib.DataFile.Decompiler;
using G3MLib.Analyzer.Decompiler;
using G3MLib.DataFile.Models;
using G3MLib.DataFile.Util;
using G3MLib.Modding.Caching;
using G3MLib.Modding.Logging;
using G3MLib.Modding.Merging;
using G3MLib.Modding.Patching;
using G3MLib.Modding.Resources;

namespace G3MLib.Tests;

[Collection(nameof(ModdingCancellationTests))]
public sealed class MergeServiceTests
{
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawDataInputWithExternalAudioGroupDoesNotTreatUnchangedSoundsAsModified(bool sequential)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-mergesndhash-").FullName;
        try
        {
            using (var group = GameMakerData.CreateNew2026LTS())
            {
                group.EmbeddedAudio.Add(new GameMakerEmbeddedAudio { Data = [1, 2, 3, 4] });
                Write(Path.Combine(directory, "audiogroup1.dat"), group);
            }

            var original = Path.Combine(directory, "original.win");
            uint baseWidth;
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                baseWidth = data.Rooms[0].Width;
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("music") });
                data.Sounds.Add(new GameMakerSound
                {
                    Name = data.Strings.MakeString("snd_music"),
                    Type = data.Strings.MakeString(".ogg"),
                    GroupID = 1,
                    AudioGroup = data.AudioGroups[1],
                    AudioID = 0,
                    Volume = 1.0f,
                });
                Write(original, data);
            }

            var soundMod = Path.Combine(directory, "sound_mod.win");
            using (var data = Read(original))
            {
                data.Sounds.ByName("snd_music").Volume = 0.25f;
                Write(soundMod, data);
            }
            var soundPatch = Path.Combine(directory, "sound.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, soundMod, soundPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);

            var roomWin = Path.Combine(directory, "room_mod.win");
            using (var data = Read(original))
            {
                data.Rooms[0].Width = baseWidth + 10;
                Write(roomWin, data);
            }

            var output = Path.Combine(directory, "merged.win");
            var cacheOptions = G3MCacheOptions.FromDirectory(Path.Combine(directory, "cache"));
            var result = await MergeService.MergePatchesAsync(
                original,
                [soundPatch, roomWin],
                new MergeOptions { ApplyPath = output, UseSequentialMerge = sequential, CacheOptions = cacheOptions },
                TestContext.Current.CancellationToken);

            Assert.True(result.Success, result.Error);
            Assert.Equal(0, result.TotalConflicts);
            using var merged = Read(output);
            Assert.Equal(0.25f, merged.Sounds.ByName("snd_music").Volume);
            Assert.Equal(baseWidth + 10, merged.Rooms[0].Width);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void ImportCode(GameMakerData data, string name, string source)
    {
        var group = new CodeImportGroup(data);
        group.QueueReplace(name, source);
        group.Import();
    }

    // Each patch adds one code entry to the same original.
    private static async Task<List<string>> CreateCodePatchesAsync(string directory, string original, params string[] codeNames)
    {
        var patches = new List<string>();
        foreach (var codeName in codeNames)
        {
            var modified = Path.Combine(directory, codeName + ".win");
            using (var data = Read(original))
            {
                ImportCode(data, codeName, "return 1;");
                Write(modified, data);
            }
            var patch = Path.Combine(directory, codeName + ".g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            patches.Add(patch);
        }
        return patches;
    }

    [Fact]
    public async Task MergedApplyKeepsTheOriginalCodeOrderAndAppendsNewCodeInPatchOrder()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-mergecodeorder-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            List<string> expected;
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_Script_zeta", "return 2;");
                ImportCode(data, "gml_Script_alpha", "return 3;");
                Write(original, data);
                expected = [.. data.Code.Select(c => c.Name.Content), "gml_Script_one", "gml_Script_two"];
            }
            var patches = await CreateCodePatchesAsync(directory, original, "gml_Script_one", "gml_Script_two");

            var output = Path.Combine(directory, "merged.win");
            Assert.True((await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output }, TestContext.Current.CancellationToken)).Success);

            using var merged = Read(output);
            Assert.Equal(expected, merged.Code.Select(c => c.Name.Content));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MergeKeepsAnUntouchedEventWhoseActionHasNoCode()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-mergeevents-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_Object_obj_keep_Step_0", "x += 1;");
                var codeless = new GameMakerGameObject.Event();
                codeless.Actions.Add(new GameMakerGameObject.EventAction { LibID = 1, ID = 603, Kind = 7, ExeType = 2 });
                data.GameObjects.ByName("obj_keep").Events[0].Add(codeless);
                Write(original, data);
            }
            var patches = await CreateCodePatchesAsync(directory, original, "gml_Object_obj_one_Create_0", "gml_Object_obj_two_Create_0");

            var output = Path.Combine(directory, "merged.win");
            Assert.True((await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output }, TestContext.Current.CancellationToken)).Success);

            using var merged = Read(output);
            var create = Assert.Single(merged.GameObjects.ByName("obj_keep").Events[0]);
            Assert.Null(Assert.Single(create.Actions).CodeId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MergeOfCodeEditsKeepsPartialCodeMetadata()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-mergemeta-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            int variableCount;
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_Script_one", "return 1;");
                ImportCode(data, "gml_Script_two", "return 2;");
                Write(original, data);
                variableCount = data.Variables.Count;
            }
            var patches = new List<string>();
            foreach (var (codeName, value) in new[] { ("gml_Script_one", 5), ("gml_Script_two", 6) })
            {
                var modified = Path.Combine(directory, codeName + ".win");
                using (var data = Read(original))
                {
                    ImportCode(data, codeName, $"return {value};");
                    Write(modified, data);
                }
                var patch = Path.Combine(directory, codeName + ".g3mpatch");
                Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
                patches.Add(patch);
            }

            var mergedPatch = Path.Combine(directory, "merged.g3mpatch");
            var output = Path.Combine(directory, "merged.win");
            Assert.True((await MergeService.MergePatchesAsync(original, patches, new MergeOptions { OutputPath = mergedPatch, ApplyPath = output }, TestContext.Current.CancellationToken)).Success);

            using (var archive = ZipFile.OpenRead(mergedPatch))
            {
                Assert.Contains(archive.Entries, e => e.FullName == "Helpers/code_patch_metadata.json");
                Assert.DoesNotContain(archive.Entries, e => e.FullName == "Helpers/variables_functions.json");
            }
            using var merged = Read(output);
            Assert.Equal(variableCount, merged.Variables.Count);
            Assert.Equal("pushi.e 5", merged.Code.ByName("gml_Script_one").Instructions[0].ToString());
            Assert.Equal("pushi.e 6", merged.Code.ByName("gml_Script_two").Instructions[0].ToString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialApplyKeepsObjectCodeOfAnEarlierPatchThatALaterCompleteCodeListDoesNotName()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqcode-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
                Write(original, data);
            var patches = await CreateCodePatchesAsync(directory, original, "gml_Object_obj_first_Create_0", "gml_Script_second");

            var first = Path.Combine(directory, "seq1.win");
            var second = Path.Combine(directory, "seq2.win");
            Assert.True((await PatchService.ApplyPatchAsync(original, patches[0], first, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var applied = await PatchService.ApplyPatchAsync(first, patches[1], second, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(second);
            var code = result.Code.ByName("gml_Object_obj_first_Create_0");
            Assert.NotNull(code);
            Assert.NotNull(result.Code.ByName("gml_Script_second"));
            var create = Assert.Single(result.GameObjects.ByName("obj_first").Events[0]);
            Assert.Same(code, Assert.Single(create.Actions).CodeId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialApplyKeepsAVariableAnEarlierPatchAddedWhenALaterPatchListsAllVariables()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqvars-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_Script_edited", "return 1;");
                Write(original, data);
            }
            var edit = Path.Combine(directory, "edit.win");
            using (var data = Read(original))
            {
                ImportCode(data, "gml_Script_edited", "global.g3m_first = 1; return 1;");
                Write(edit, data);
            }
            var editPatch = Path.Combine(directory, "edit.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, edit, editPatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            // A patch that adds code carries the full variable table of its own target, which lacks g3m_first
            var addPatch = (await CreateCodePatchesAsync(directory, original, "gml_Object_obj_second_Create_0"))[0];

            var first = Path.Combine(directory, "seq1.win");
            var second = Path.Combine(directory, "seq2.win");
            Assert.True((await PatchService.ApplyPatchAsync(original, editPatch, first, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var applied = await PatchService.ApplyPatchAsync(first, addPatch, second, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(second);
            var used = result.Code.ByName("gml_Script_edited").Instructions.Select(i => i.ValueVariable).Single(v => v?.Name?.Content == "g3m_first");
            Assert.Contains(used, result.Variables);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyDropsAVariableOnlyTheReplacedCodeUsedWhenTheFullTableDoesNotListIt()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-dropvar-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_Script_edited", "global.g3m_old = 1; return 1;");
                Write(original, data);
            }
            var modified = Path.Combine(directory, "modified.win");
            int expectedVariables;
            using (var data = Read(original))
            {
                ImportCode(data, "gml_Script_edited", "return 1;");
                ImportCode(data, "gml_Script_added", "return 2;");
                data.Variables.Remove(data.Variables.Single(v => v.Name.Content == "g3m_old"));
                expectedVariables = data.Variables.Count;
                Write(modified, data);
            }
            var patch = Path.Combine(directory, "change.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);

            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(output);
            Assert.Equal(expectedVariables, result.Variables.Count);
            Assert.DoesNotContain(result.Variables, v => v.Name.Content == "g3m_old");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyRemovesTheCodeOfAFunctionScriptThePatchDeleted()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-delfunc-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_GlobalScript_holder", "function g3m_gone() { return 1; }");
                Write(original, data);
            }
            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                Assert.NotNull(data.Code.ByName("gml_Script_g3m_gone")?.ParentEntry);
                var group = new CodeImportGroup(data);
                group.QueueReplace("gml_GlobalScript_holder", "return 0;");
                group.QueueReplace("gml_Script_added", "return 2;");
                group.Import();
                data.Code.Remove(data.Code.ByName("gml_Script_g3m_gone"));
                data.Scripts.Remove(data.Scripts.ByName("g3m_gone"));
                Write(modified, data);
            }
            var patch = Path.Combine(directory, "change.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);

            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(output);
            Assert.Null(result.Code.ByName("gml_Script_g3m_gone"));
            Assert.Null(result.Scripts.ByName("g3m_gone"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialApplyKeepsTheCodeOrderOfAnEarlierPatch()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqcodeorder-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
                Write(original, data);
            var patches = await CreateCodePatchesAsync(directory, original, "gml_Script_first", "gml_Script_second");

            var first = Path.Combine(directory, "seq1.win");
            var second = Path.Combine(directory, "seq2.win");
            Assert.True((await PatchService.ApplyPatchAsync(original, patches[0], first, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var applied = await PatchService.ApplyPatchAsync(first, patches[1], second, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var afterFirst = Read(first);
            using var afterSecond = Read(second);
            List<string> expected = [.. afterFirst.Code.Select(c => c.Name.Content), "gml_Script_second"];
            Assert.Equal(expected, afterSecond.Code.Select(c => c.Name.Content));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void AddSpriteWithFrame(GameMakerData data, string name, ushort sourceX)
    {
        var item = new GameMakerTexturePageItem { TexturePage = data.EmbeddedTextures[0], SourceX = sourceX, SourceWidth = 1, SourceHeight = 1, TargetWidth = 1, TargetHeight = 1, BoundingWidth = 1, BoundingHeight = 1 };
        data.TexturePageItems.Add(item);
        var sprite = new GameMakerSprite { Name = data.Strings.MakeString(name), Width = 1, Height = 1 };
        sprite.Textures.Add(new GameMakerSprite.TextureEntry { Texture = item });
        data.Sprites.Add(sprite);
    }

    [Fact]
    public async Task SequentialApplyKeepsTheFramesOfAnEarlierPatchsSprite()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqtpi-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                AddSpriteWithFrame(data, "spr_base", 0);
                Write(original, data);
            }
            var patches = new List<string>();
            foreach (var (name, sourceX) in new[] { ("spr_first", (ushort)1), ("spr_second", (ushort)2) })
            {
                var modified = Path.Combine(directory, name + ".win");
                using (var data = Read(original))
                {
                    AddSpriteWithFrame(data, name, sourceX);
                    Write(modified, data);
                }
                var patch = Path.Combine(directory, name + ".g3mpatch");
                Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
                patches.Add(patch);
            }

            var first = Path.Combine(directory, "seq1.win");
            var second = Path.Combine(directory, "seq2.win");
            Assert.True((await PatchService.ApplyPatchAsync(original, patches[0], first, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var applied = await PatchService.ApplyPatchAsync(first, patches[1], second, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(second);
            Assert.Equal(0, result.Sprites.ByName("spr_base").Textures[0].Texture!.SourceX);
            Assert.Equal(1, result.Sprites.ByName("spr_first").Textures[0].Texture!.SourceX);
            Assert.Equal(2, result.Sprites.ByName("spr_second").Textures[0].Texture!.SourceX);
            Assert.Equal(3, result.TexturePageItems.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyOfAPatchThatDeletesASpriteKeepsTheTargetTexturePageItems()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-deltpi-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                AddSpriteWithFrame(data, "spr_base", 0);
                AddSpriteWithFrame(data, "spr_gone", 1);
                Write(original, data);
            }
            var modified = Path.Combine(directory, "modified.win");
            int expectedItems;
            using (var data = Read(original))
            {
                var gone = data.Sprites.ByName("spr_gone");
                data.TexturePageItems.Remove(gone.Textures[0].Texture!);
                data.Sprites.Remove(gone);
                AddSpriteWithFrame(data, "spr_new", 2);
                expectedItems = data.TexturePageItems.Count;
                Write(modified, data);
            }
            var patch = Path.Combine(directory, "change.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);

            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(output);
            Assert.Null(result.Sprites.ByName("spr_gone"));
            Assert.Equal(2, result.Sprites.ByName("spr_new").Textures[0].Texture!.SourceX);
            Assert.Equal(expectedItems, result.TexturePageItems.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialApplyPointsALaterPatchsCodeAtItsOwnSpriteWhenTheSpriteLandsAtAnotherIndex()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqcodeidx-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                AddSpriteWithFrame(data, "spr_base", 0);
                Write(original, data);
            }
            var patches = new List<string>();
            foreach (var (name, sourceX) in new[] { ("first", (ushort)1), ("second", (ushort)2) })
            {
                var modified = Path.Combine(directory, name + ".win");
                using (var data = Read(original))
                {
                    AddSpriteWithFrame(data, "spr_" + name, sourceX);
                    ImportCode(data, "gml_Script_draw_" + name, $"draw_sprite(spr_{name}, 0, 0, 0);");
                    Write(modified, data);
                }
                var patch = Path.Combine(directory, name + ".g3mpatch");
                Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
                patches.Add(patch);
            }

            var first = Path.Combine(directory, "seq1.win");
            var second = Path.Combine(directory, "seq2.win");
            Assert.True((await PatchService.ApplyPatchAsync(original, patches[0], first, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var applied = await PatchService.ApplyPatchAsync(first, patches[1], second, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(second);
            // pushref.i carries the asset type in the high byte and the asset index in the low 24 bits
            int DrawnSprite(string code) => int.Parse(result.Code.ByName(code).Instructions.Select(i => i.ToString()).Single(i => i.StartsWith("pushref.i ", StringComparison.Ordinal))["pushref.i ".Length..], CultureInfo.InvariantCulture) & 0xFFFFFF;
            Assert.Equal(result.Sprites.IndexOf(result.Sprites.ByName("spr_first")), DrawnSprite("gml_Script_draw_first"));
            Assert.Equal(result.Sprites.IndexOf(result.Sprites.ByName("spr_second")), DrawnSprite("gml_Script_draw_second"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialApplyKeepsTheTextureOfAnEarlierPatchsBackgroundWhenALaterPatchOnlyAddsASprite()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqbgtpi-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                AddSpriteWithFrame(data, "spr_base", 0);
                Write(original, data);
            }
            var backgroundMod = Path.Combine(directory, "background.win");
            using (var data = Read(original))
            {
                var item = new GameMakerTexturePageItem { TexturePage = data.EmbeddedTextures[0], SourceX = 1, SourceWidth = 1, SourceHeight = 1, TargetWidth = 1, TargetHeight = 1, BoundingWidth = 1, BoundingHeight = 1 };
                data.TexturePageItems.Add(item);
                data.Backgrounds.Add(new GameMakerBackground { Name = data.Strings.MakeString("bg_first"), Texture = item, GMS2TileCount = 0 });
                Write(backgroundMod, data);
            }
            var spriteMod = Path.Combine(directory, "sprite.win");
            using (var data = Read(original))
            {
                AddSpriteWithFrame(data, "spr_second", 2);
                Write(spriteMod, data);
            }
            var patches = new List<string>();
            foreach (var modified in new[] { backgroundMod, spriteMod })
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
            Assert.Equal(1, result.Backgrounds.ByName("bg_first").Texture!.SourceX);
            Assert.Equal(2, result.Sprites.ByName("spr_second").Textures[0].Texture!.SourceX);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyDropsAScriptOlderVersionsNamedAfterItsCode()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-bogusscript-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_Script_kept", "return 1;");
                Write(original, data);
            }
            var patch = (await CreateCodePatchesAsync(directory, original, "gml_Script_added"))[0];
            var based = Path.Combine(directory, "based.win");
            using (var data = Read(original))
            {
                data.Scripts.Add(new GameMakerScript { Name = data.Strings.MakeString("gml_Script_kept"), Code = data.Code.ByName("gml_Script_kept") });
                Write(based, data);
            }

            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(based, patch, output, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(output);
            Assert.Null(result.Scripts.ByName("gml_Script_kept"));
            Assert.NotNull(result.Scripts.ByName("kept"));
            Assert.NotNull(result.Scripts.ByName("added"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyKeepsAFunctionScriptNamedAfterItsChildCode()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-funcscript-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_Script_kept", "return 1;");
                Write(original, data);
            }
            var patch = (await CreateCodePatchesAsync(directory, original, "gml_Script_added"))[0];
            var based = Path.Combine(directory, "based.win");
            using (var data = Read(original))
            {
                // Struct and anonymous functions of GameMaker 2.3+ are scripts named like their child code entry
                ImportCode(data, "gml_GlobalScript_holder", "function g3m_inner() { return 1; }");
                var child = data.Code.ByName("gml_Script_g3m_inner");
                Assert.NotNull(child.ParentEntry);
                var function = data.Scripts.Single(script => script.Code == child);
                function.Name = child.Name;
                function.IsConstructor = true;
                Write(based, data);
            }

            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(based, patch, output, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(output);
            Assert.True(result.Scripts.ByName("gml_Script_g3m_inner").IsConstructor);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ImportOfAnIndexedTexturePageItemListKeepsTheItemsItDoesNotName()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-sparsetpi-").FullName;
        try
        {
            using var data = GameMakerData.CreateNew2026LTS();
            data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
            for (var i = 0; i < 3; i++)
                data.TexturePageItems.Add(new GameMakerTexturePageItem { TexturePage = data.EmbeddedTextures[0], SourceX = (ushort)i, SourceWidth = 1, SourceHeight = 1 });
            File.WriteAllText(Path.Combine(directory, "texture_page_items.json"), "[{\"index\":2,\"sourceX\":3,\"sourceWidth\":1,\"sourceHeight\":1,\"texturePageIndex\":0}]");

            Assert.True(ResourceImportService.Import("TexturePageItems", data, directory, TestContext.Current.CancellationToken));

            Assert.Equal(3, data.TexturePageItems.Count);
            Assert.Equal(3, data.TexturePageItems[2].SourceX);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AssetOrderImportOutsideAPatchKeepsOnlyTheListedScripts()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-orderscripts-").FullName;
        try
        {
            using var data = GameMakerData.CreateNew2026LTS();
            foreach (var name in new[] { "a", "b", "c" })
                ImportCode(data, "gml_Script_" + name, "return 1;");
            File.WriteAllLines(Path.Combine(directory, "asset_order.txt"), ["@@scripts@@", "b", "a"]);

            ResourceImportService.ImportAssetOrder(data, directory, TestContext.Current.CancellationToken);

            Assert.Equal(["b", "a"], data.Scripts.Select(s => s.Name.Content));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialApplyKeepsASecondCodeOccurrenceAnEarlierPatchAdded()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqdupcode-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_Script_twice", "return 1;");
                Write(original, data);
            }
            var duplicate = Path.Combine(directory, "duplicate.win");
            using (var data = Read(original))
            {
                // A second entry with the same name, compiled on its own so it has its own instructions
                ImportCode(data, "gml_Script_copy", "return 2;");
                data.Scripts.Remove(data.Scripts.ByName("copy"));
                data.Code.ByName("gml_Script_copy").Name = data.Code.ByName("gml_Script_twice").Name;
                Write(duplicate, data);
            }
            var duplicatePatch = Path.Combine(directory, "duplicate.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, duplicate, duplicatePatch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var laterPatch = (await CreateCodePatchesAsync(directory, original, "gml_Script_later"))[0];

            var step1 = Path.Combine(directory, "seq1.win");
            var step2 = Path.Combine(directory, "seq2.win");
            var dup = await PatchService.ApplyPatchAsync(original, duplicatePatch, step1, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(dup.Success, dup.Error);
            using (var afterFirst = Read(step1))
                Assert.Equal(2, afterFirst.Code.Count(c => c.Name.Content == "gml_Script_twice"));
            var applied = await PatchService.ApplyPatchAsync(step1, laterPatch, step2, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(step2);
            Assert.Equal(2, result.Code.Count(c => c.Name.Content == "gml_Script_twice"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyRemovesAGlobalScriptWithFunctionsThePatchDeleted()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-delglobal-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_GlobalScript_holder", "function g3m_inner() { return 1; }");
                Write(original, data);
            }
            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                ImportCode(data, "gml_Script_added", "return 2;");
                var holder = data.Code.ByName("gml_GlobalScript_holder");
                foreach (var child in holder.ChildEntries.ToList())
                {
                    data.Code.Remove(child);
                    foreach (var script in data.Scripts.Where(script => script.Code == child).ToList())
                        data.Scripts.Remove(script);
                }
                data.GlobalInitScripts.Remove(data.GlobalInitScripts.Single(g => g.Code == holder));
                data.Code.Remove(holder);
                Write(modified, data);
            }
            var patch = Path.Combine(directory, "change.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);

            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(output);
            Assert.Null(result.Code.ByName("gml_GlobalScript_holder"));
            Assert.Null(result.Code.ByName("gml_Script_g3m_inner"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialApplyKeepsThePageAnEarlierPatchsSpriteUsesWhenALaterPatchRedrawsIt()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqpage-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            byte[] firstPixels, secondPixels;
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                AddSpriteWithFrame(data, "spr_base", 0);
                Write(original, data);
            }
            // Each patch draws into the shared page: the first for its new sprite, the second for its own
            byte[] Redraw(GameMakerData data, byte value)
            {
                var image = new GMImage(4, 4);
                image.GetData().AsSpan().Fill(value);
                data.EmbeddedTextures[0].TextureData.Image = image.ConvertToPng();
                return data.EmbeddedTextures[0].TextureData.Image.GetData();
            }
            var firstMod = Path.Combine(directory, "first.win");
            using (var data = Read(original))
            {
                firstPixels = Redraw(data, 0x11);
                AddSpriteWithFrame(data, "spr_first", 1);
                Write(firstMod, data);
            }
            var secondMod = Path.Combine(directory, "second.win");
            using (var data = Read(original))
            {
                secondPixels = Redraw(data, 0x22);
                AddSpriteWithFrame(data, "spr_second", 2);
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
            using (var afterFirst = Read(first))
                Assert.Equal(firstPixels, afterFirst.Sprites.ByName("spr_first").Textures[0].Texture!.TexturePage!.TextureData.Image.GetData());
            var applied = await PatchService.ApplyPatchAsync(first, patches[1], second, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(second);
            Assert.Equal(firstPixels, result.Sprites.ByName("spr_first").Textures[0].Texture!.TexturePage!.TextureData.Image.GetData());
            Assert.Equal(secondPixels, result.Sprites.ByName("spr_second").Textures[0].Texture!.TexturePage!.TextureData.Image.GetData());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialApplyKeepsThePageAnEarlierPatchsSpriteUsesWhenALaterPatchMovesItToATextureGroup()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqextpage-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                AddSpriteWithFrame(data, "spr_base", 0);
                Write(original, data);
            }
            byte[] firstPixels;
            var firstMod = Path.Combine(directory, "first.win");
            using (var data = Read(original))
            {
                var image = new GMImage(4, 4);
                image.GetData().AsSpan().Fill(0x11);
                data.EmbeddedTextures[0].TextureData.Image = image.ConvertToPng();
                firstPixels = data.EmbeddedTextures[0].TextureData.Image.GetData();
                AddSpriteWithFrame(data, "spr_first", 1);
                Write(firstMod, data);
            }
            var secondMod = Path.Combine(directory, "second.win");
            using (var data = Read(original))
            {
                var page = data.EmbeddedTextures[0];
                (page.TextureExternal, page.TextureData, page.TextureWidth, page.TextureHeight, page.IndexInGroup, page.ExternalBlockSize) = (true, null!, 64, 32, 2, 900);
                AddSpriteWithFrame(data, "spr_second", 2);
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
            var firstPage = result.Sprites.ByName("spr_first").Textures[0].Texture!.TexturePage!;
            Assert.False(firstPage.TextureExternal);
            Assert.Equal(firstPixels, firstPage.TextureData.Image.GetData());
            Assert.True(result.Sprites.ByName("spr_second").Textures[0].Texture!.TexturePage!.TextureExternal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Such a name has a second archive key that older patches used; the metadata lists only the current one.
    [Fact]
    public async Task ApplyKeepsANewCodeEntryWhoseNameLooksLikeAHashedFolderName()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-hashname-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                ImportCode(data, "gml_Script_base", "return 1;");
                Write(original, data);
            }
            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                ImportCode(data, "gml_Script_demo__0123456789ab", "return 2;");
                Write(modified, data);
            }
            var patch = Path.Combine(directory, "change.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);

            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(output);
            Assert.NotNull(result.Code.ByName("gml_Script_demo__0123456789ab"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // The later patch only moves a texture page item, so its asset order names no sprites.
    [Fact]
    public async Task SequentialApplyKeepsTheItemOfAnEarlierPatchsSpriteWhenALaterPatchOnlyMovesAnItem()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqitem-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                AddSpriteWithFrame(data, "spr_base", 0);
                Write(original, data);
            }
            var firstMod = Path.Combine(directory, "first.win");
            using (var data = Read(original))
            {
                AddSpriteWithFrame(data, "spr_first", 1);
                Write(firstMod, data);
            }
            var secondMod = Path.Combine(directory, "second.win");
            using (var data = Read(original))
            {
                data.Sprites.ByName("spr_base").Textures[0].Texture!.SourceX = 3;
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
            Assert.Equal(3, result.Sprites.ByName("spr_base").Textures[0].Texture!.SourceX);
            Assert.Equal(1, result.Sprites.ByName("spr_first").Textures[0].Texture!.SourceX);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // The earlier patch's object still uses the sprite the later patch deletes, so the sprite stays and the later patch's code is rebuilt.
    [Fact]
    public async Task SequentialApplyRebuildsCodeAfterASpriteItDeletesStaysForAnEarlierPatch()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqdel-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                AddSpriteWithFrame(data, "spr_old", 0);
                AddSpriteWithFrame(data, "spr_after", 1);
                ImportCode(data, "gml_Script_base", "return 1;");
                Write(original, data);
            }
            var firstMod = Path.Combine(directory, "first.win");
            using (var data = Read(original))
            {
                data.GameObjects.Add(new GameMakerGameObject { Name = data.Strings.MakeString("obj_new"), Sprite = data.Sprites.ByName("spr_old") });
                Write(firstMod, data);
            }
            var secondMod = Path.Combine(directory, "second.win");
            using (var data = Read(original))
            {
                data.Sprites.Remove(data.Sprites.ByName("spr_old"));
                ImportCode(data, "gml_Script_pick", "return spr_after;");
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
            Assert.NotNull(result.Sprites.ByName("spr_old"));
            var source = new DecompileContext(new GlobalDecompileContext(result), result.Code.ByName("gml_Script_pick"), result.ToolInfo.DecompilerSettings).DecompileToString();
            Assert.Contains("spr_after", source);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // The first patch moves a function to another script and carries only the code it changed, as assembly only, as for
    // code the decompiler cannot read; the second patch adds code, so it lists all code, or only changes other code.
    private static async Task<(string Original, List<string> Patches)> CreateMovedFunctionPatchesAsync(string directory, bool secondAddsCode = true)
    {
        var original = Path.Combine(directory, "original.win");
        using (var data = GameMakerData.CreateNew2026LTS())
        {
            var group = new CodeImportGroup(data);
            group.QueueReplace("gml_GlobalScript_scr_a", "function foo() { return 1; }");
            group.QueueReplace("gml_GlobalScript_scr_b", "global.b = 2;");
            group.QueueReplace("gml_GlobalScript_scr_c", "global.b = 4;");
            group.Import();
            Write(original, data);
        }
        var moved = Path.Combine(directory, "moved.win");
        using (var data = Read(original))
        {
            var group = new CodeImportGroup(data);
            group.QueueReplace("gml_GlobalScript_scr_a", "global.b = 3;");
            group.QueueReplace("gml_GlobalScript_scr_b", "global.b = 2;\nfunction foo() { return 1; }");
            group.Import();
            Write(moved, data);
        }
        var added = Path.Combine(directory, "added.win");
        using (var data = Read(original))
        {
            ImportCode(data, secondAddsCode ? "gml_Script_extra" : "gml_GlobalScript_scr_c", secondAddsCode ? "return 3;" : "global.b = 5;");
            Write(added, data);
        }
        var patches = new List<string>();
        foreach (var modified in new[] { moved, added })
        {
            var patch = Path.ChangeExtension(modified, ".g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            patches.Add(patch);
        }
        using (var archive = ZipFile.Open(patches[0], ZipArchiveMode.Update))
        {
            Assert.NotNull(archive.GetEntry("Helpers/code_patch_metadata.json"));
            foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".gml", StringComparison.Ordinal)).ToList())
                entry.Delete();
        }
        return (original, patches);
    }

    [Fact]
    public async Task ApplyPutsAFunctionUnderTheScriptAnAssemblyOnlyPatchMovedItTo()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-movefn-").FullName;
        try
        {
            var (original, patches) = await CreateMovedFunctionPatchesAsync(directory);
            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patches[0], output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(output);
            var foo = Assert.Single(result.Code, c => c.Name.Content == "gml_Script_foo");
            Assert.Equal("gml_GlobalScript_scr_b", foo.ParentEntry?.Name.Content);
            Assert.Empty(result.Code.ByName("gml_GlobalScript_scr_a").ChildEntries);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MergeKeepsAFunctionUnderTheScriptAPatchMovedItTo(bool secondAddsCode)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-movefnmerge-").FullName;
        try
        {
            var (original, patches) = await CreateMovedFunctionPatchesAsync(directory, secondAddsCode);
            var output = Path.Combine(directory, "merged.win");
            var merged = await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output }, TestContext.Current.CancellationToken);
            Assert.True(merged.Success, merged.Error);

            using var result = Read(output);
            var foo = Assert.Single(result.Code, c => c.Name.Content == "gml_Script_foo");
            Assert.Equal("gml_GlobalScript_scr_b", foo.ParentEntry?.Name.Content);
            Assert.Equal(secondAddsCode, result.Code.ByName("gml_Script_extra") != null);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static TheoryData<bool, bool, bool, bool, bool> MovedFunctionMerges
    {
        get
        {
            var rows = new TheoryData<bool, bool, bool, bool, bool>();
            for (var i = 0; i < 32; i++)
                rows.Add((i & 1) != 0, (i & 2) != 0, (i & 4) != 0, (i & 8) != 0, (i & 16) != 0);
            return rows;
        }
    }

    // One patch moves foo from scr_a to scr_b; the other changes scr_a or scr_b too
    [Theory]
    [MemberData(nameof(MovedFunctionMerges))]
    public async Task MergeOfTwoPatchesThatChangeAScriptAFunctionMovesInOrOutOf(bool moverFirst, bool codeMerge, bool asmOnly, bool changesOldScript, bool addsCode)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-movefnboth-").FullName;
        try
        {
            const string baseA = "global.a1 = 1;\nglobal.a2 = 2;\nglobal.a3 = 3;\nglobal.a4 = 4;\n";
            const string baseB = "global.b1 = 1;\nglobal.b2 = 2;\nglobal.b3 = 3;\nglobal.b4 = 4;\n";
            const string foo = "function foo() { return 1; }\n";
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                var group = new CodeImportGroup(data);
                group.QueueReplace("gml_GlobalScript_scr_a", baseA + foo);
                group.QueueReplace("gml_GlobalScript_scr_b", baseB);
                group.Import();
                Write(original, data);
            }
            var moved = Path.Combine(directory, "moved.win");
            using (var data = Read(original))
            {
                var group = new CodeImportGroup(data);
                group.QueueReplace("gml_GlobalScript_scr_a", baseA);
                group.QueueReplace("gml_GlobalScript_scr_b", baseB + foo);
                group.Import();
                Write(moved, data);
            }
            var other = Path.Combine(directory, "other.win");
            using (var data = Read(original))
            {
                var group = new CodeImportGroup(data);
                if (changesOldScript)
                    group.QueueReplace("gml_GlobalScript_scr_a", baseA.Replace("a1 = 1", "a1 = 9") + foo);
                else
                    group.QueueReplace("gml_GlobalScript_scr_b", baseB.Replace("b1 = 1", "b1 = 9"));
                group.Import();
                if (addsCode)
                    ImportCode(data, "gml_Script_extra", "return 3;");
                Write(other, data);
            }
            var patches = new List<string>();
            foreach (var modified in moverFirst ? new[] { moved, other } : [other, moved])
            {
                var patch = Path.ChangeExtension(modified, ".g3mpatch");
                Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
                if (asmOnly)
                {
                    using var archive = ZipFile.Open(patch, ZipArchiveMode.Update);
                    foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".gml", StringComparison.Ordinal)).ToList())
                        entry.Delete();
                }
                patches.Add(patch);
            }
            var output = Path.Combine(directory, "merged.win");
            var merged = await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output, UseCodeMerge = codeMerge }, TestContext.Current.CancellationToken);
            Assert.True(merged.Success, merged.Error);

            // Code without GML cannot be merged: the last patch wins and the conflict is reported
            var mergesText = codeMerge && !asmOnly;
            Assert.Equal(mergesText ? (0, 1) : (1, 0), (merged.TotalConflicts, merged.AutoMerged));
            using var result = Read(output);
            string[] parents = mergesText || !moverFirst ? ["gml_GlobalScript_scr_b"]
                : changesOldScript ? ["gml_GlobalScript_scr_a", "gml_GlobalScript_scr_b"] : [];
            Assert.Equal(parents, result.Code.Where(c => c.Name.Content == "gml_Script_foo").Select(c => c.ParentEntry.Name.Content));
            var context = new GlobalDecompileContext(result);
            foreach (var script in new[] { "a", "b" })
            {
                var text = new DecompileContext(context, result.Code.ByName("gml_GlobalScript_scr_" + script)).DecompileToString();
                Assert.Equal(parents.Contains("gml_GlobalScript_scr_" + script), text.Contains("function foo()", StringComparison.Ordinal));
                var changed = changesOldScript == (script == "a") && (mergesText || moverFirst);
                Assert.Contains($"global.{script}1 = {(changed ? 9 : 1)};", text, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyOfAPatchWithTwoCodeOccurrencesAndANewSpriteSucceeds()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-dupsprite-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                AddSpriteWithFrame(data, "spr_base", 0);
                ImportCode(data, "gml_Script_twice", "return 1;");
                Write(original, data);
            }
            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                ImportCode(data, "gml_Script_twice", "return spr_base;");
                ImportCode(data, "gml_Script_copy", "return 2;");
                data.Scripts.Remove(data.Scripts.ByName("copy"));
                data.Code.ByName("gml_Script_copy").Name = data.Code.ByName("gml_Script_twice").Name;
                AddSpriteWithFrame(data, "spr_new", 1);
                Write(modified, data);
            }
            var patch = Path.Combine(directory, "change.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);

            var output = Path.Combine(directory, "out.win");
            var applied = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);

            using var result = Read(output);
            Assert.Equal(2, result.Code.Count(c => c.Name.Content == "gml_Script_twice"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialApplyKeepsAnEarlierPatchsEventWhenALaterPatchRebuildsShiftedCode()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqshiftevent-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                AddSpriteWithFrame(data, "spr_a", 0);
                AddSpriteWithFrame(data, "spr_b", 1);
                ImportCode(data, "gml_Object_obj_user_Create_0", "sprite_index = spr_b;");
                Write(original, data);
            }
            var firstMod = Path.Combine(directory, "first.win");
            using (var data = Read(original))
            {
                ImportCode(data, "gml_Object_obj_user_Step_0", "x += 1;");
                Write(firstMod, data);
            }
            var secondMod = Path.Combine(directory, "second.win");
            using (var data = Read(original))
            {
                var item = new GameMakerTexturePageItem { TexturePage = data.EmbeddedTextures[0], SourceX = 2, SourceWidth = 1, SourceHeight = 1, TargetWidth = 1, TargetHeight = 1, BoundingWidth = 1, BoundingHeight = 1 };
                data.TexturePageItems.Add(item);
                var sprite = new GameMakerSprite { Name = data.Strings.MakeString("spr_new"), Width = 1, Height = 1 };
                sprite.Textures.Add(new GameMakerSprite.TextureEntry { Texture = item });
                data.Sprites.Insert(0, sprite);
                ImportCode(data, "gml_Object_obj_user_Create_0", "sprite_index = spr_b;");
                ImportCode(data, "gml_Script_second", "return 1;");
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
            var step = Assert.Single(result.GameObjects.ByName("obj_user").Events[3]);
            Assert.Same(result.Code.ByName("gml_Object_obj_user_Step_0"), Assert.Single(step.Actions).CodeId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TextureSlotsLeaveAnExternalPageThePatchOnlyDescribesInPlace()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureExternal = true, TextureData = null!, TextureWidth = 64, TextureHeight = 32 });
        AddSpriteWithFrame(data, "spr_earlier", 0);
        var pfs = new PatchFileSystem();
        pfs.AddTextFile("Helpers/asset_order.txt", "@@sprites@@\nspr_patch\n");
        pfs.AddTextFile("Helpers/texture_page_items.json", "[[0,0,0,1,1,0,0,1,1,1,1]]");
        pfs.AddTextFile("EmbeddedTextures/texture_0000/texture_0000.json", "{\"external\":true,\"index\":0}");
        try
        {
            ResourceImportService.SetTextureSlots(data, pfs);
            Assert.Equal(0, ResourceImportService.TexturePageSlot(0));
        }
        finally
        {
            ResourceImportService.SetTextureSlots(null, null);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task TextureSlotsIgnoreABogusPageIndex()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
        AddSpriteWithFrame(data, "spr_earlier", 0);
        var pfs = new PatchFileSystem();
        pfs.AddTextFile("Helpers/asset_order.txt", "@@sprites@@\nspr_patch\n");
        pfs.AddTextFile("Helpers/texture_page_items.json", "[[2000000000,0,0,1,1,0,0,1,1,1,1]]");

        await Task.Run(() => ResourceImportService.SetTextureSlots(data, pfs), TestContext.Current.CancellationToken);
        ResourceImportService.SetTextureSlots(null, null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedMergeCleansUpConvertedPatchInputs(bool failInZipLoad)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-mergetemp-").FullName;
        var tempDir = Path.Combine(directory, "temp");
        Directory.CreateDirectory(tempDir);
        TempRoot.Redirect(tempDir);
        try
        {
            var original = Path.Combine(directory, "original.win");
            var modified = Path.Combine(directory, "modified.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                Write(original, data);
                data.Rooms[0].Width++;
                Write(modified, data);
            }

            var bad = Path.Combine(directory, failInZipLoad ? "corrupt.g3mpatch" : "corrupt.xdelta");
            await File.WriteAllTextAsync(bad, "not a valid archive or patch", TestContext.Current.CancellationToken);

            var result = await MergeService.MergePatchesAsync(
                original,
                [modified, bad],
                new MergeOptions { OutputPath = Path.Combine(directory, "out.g3mpatch") },
                TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            var leaked = Directory.GetFileSystemEntries(tempDir, "*", SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(path) is not ("g3mlib_seq_hash" or "g3mlib_seq_import"))
                .ToArray();
            Assert.Empty(leaked);
        }
        finally
        {
            TempRoot.Redirect(null);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FastMergeReleasesOriginalDataBeforeManifestAndApply()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-mergemem-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            var patch1 = Path.Combine(directory, "patch1.g3mpatch");
            var patch2 = Path.Combine(directory, "patch2.g3mpatch");

            using (var data = GameMakerData.CreateNew2026LTS())
            {
                // Entries under the spill size stay in memory after a read, so the released data shows in the heap
                for (var i = 0; i < 16 * 17; i++)
                    data.EmbeddedAudio.Add(new GameMakerEmbeddedAudio { Data = new byte[AudioSpill.MinLength - 1] });
                Write(original, data);

                var mod1 = Path.Combine(directory, "mod1.win");
                data.Rooms[0].Width += 10;
                Write(mod1, data);
                Assert.True((await PatchService.CreatePatchAsync(original, mod1, patch1, cancellationToken: TestContext.Current.CancellationToken)).Success);

                var mod2 = Path.Combine(directory, "mod2.win");
                data.Rooms[0].Width -= 10;
                data.Rooms[0].Height += 20;
                Write(mod2, data);
                Assert.True((await PatchService.CreatePatchAsync(original, mod2, patch2, cancellationToken: TestContext.Current.CancellationToken)).Success);
            }

            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            long memoryBeforeRelease = 0;
            long memoryAfterRelease = 0;
            using (LogService.BeginScope(null, progress =>
            {
                if (progress.Total == 100 && progress.Current == 65)
                    memoryBeforeRelease = GC.GetTotalMemory(forceFullCollection: true);
                else if (progress.Total == 100 && progress.Current == 75)
                    memoryAfterRelease = GC.GetTotalMemory(forceFullCollection: true);
            }))
            {
                var output = Path.Combine(directory, "merged.g3mpatch");
                var result = await MergeService.MergePatchesAsync(
                    original,
                    [patch1, patch2],
                    new MergeOptions { OutputPath = output },
                    TestContext.Current.CancellationToken);
                Assert.True(result.Success, result.Error);
            }

            Assert.True(memoryBeforeRelease > 0);
            Assert.True(memoryAfterRelease > 0);
            Assert.True(memoryBeforeRelease - memoryAfterRelease >= 12L * 1024 * 1024,
                $"Expected original data payload to be collected (before={memoryBeforeRelease}, after={memoryAfterRelease}).");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
