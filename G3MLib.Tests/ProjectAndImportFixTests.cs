using System.Text;
using System.Text.Json;
using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.DataFile.Project;
using G3MLib.DataFile.Util;
using G3MLib.Modding.Resources;
using ImageMagick;

namespace G3MLib.Tests;

public sealed class ProjectAndImportFixTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"G3MLibFixes-{Guid.NewGuid():N}");

    public ProjectAndImportFixTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        ResourceImportService.SetDataPaths(null, null);
        ResourceImportService.SetPatchFileSystem(null);
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string FixtureCopy(string fixture)
    {
        var path = Path.Combine(_root, fixture);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), path, overwrite: true);
        return path;
    }

    private static byte[] MakePng(uint width, uint height, MagickColor color)
    {
        using var img = new MagickImage(color, width, height);
        img.Format = MagickFormat.Png;
        return img.ToByteArray();
    }

    private static byte[] MakeAudioGroupBytes(params byte[][] entries)
    {
        using var data = GameMakerData.CreateNew2026LTS();
        foreach (var entry in entries)
        {
            data.EmbeddedAudio.Add(new GameMakerEmbeddedAudio { Data = entry });
        }
        using MemoryStream stream = new();
        GameMakerIO.Write(stream, data);
        return stream.ToArray();
    }

    private static byte[][] ReadAudioGroupEntries(string path)
    {
        using var stream = File.OpenRead(path);
        using var data = GameMakerIO.Read(stream);
        return [.. data.EmbeddedAudio.Select(audio => audio.Data)];
    }

    [Fact]
    public void BuildHashesNormalizedTextWithoutRewritingFiles()
    {
        var baseFile = FixtureCopy("data-2026.win");
        var projectDir = Path.Combine(_root, "project");
        G3MProjectResult exported;
        using (var input = File.OpenRead(baseFile))
        using (var data = GameMakerIO.Read(input))
        {
            exported = G3MProjectService.Export(data, projectDir, baseFile, new G3MProjectOptions { Name = "Test" }, cancellationToken: TestContext.Current.CancellationToken);
        }

        var objectJson = Path.Combine(projectDir, "objects", "obj_probe__idx0000", "object.json");
        var originalText = File.ReadAllText(objectJson, Encoding.UTF8);
        var crlfWithBom = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(originalText.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n")).ToArray();
        File.WriteAllBytes(objectJson, crlfWithBom);

        var rebuilt = Path.Combine(_root, "rebuilt.win");
        var built = G3MProjectService.Build(exported.Path, baseFile, rebuilt);

        Assert.Empty(built.Warnings);
        Assert.Equal(0, built.Resources);
        Assert.Equal(exported.Resources, built.Unchanged);
        Assert.Equal(crlfWithBom, File.ReadAllBytes(objectJson));
    }

    [Fact]
    public void BuildThrowsOnResourceImportFailure()
    {
        var baseFile = FixtureCopy("data-2026.win");
        var projectDir = Path.Combine(_root, "project");
        G3MProjectResult exported;
        using (var input = File.OpenRead(baseFile))
        using (var data = GameMakerIO.Read(input))
        {
            exported = G3MProjectService.Export(data, projectDir, baseFile, new G3MProjectOptions { Name = "Test" }, cancellationToken: TestContext.Current.CancellationToken);
        }

        var objectJson = Path.Combine(projectDir, "objects", "obj_probe__idx0000", "object.json");
        File.WriteAllText(objectJson, "{broken json");

        var rebuilt = Path.Combine(_root, "rebuilt.win");
        var ex = Assert.Throws<ProjectException>(() => G3MProjectService.Build(exported.Path, baseFile, rebuilt));
        Assert.Contains("GameObjects", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(rebuilt));
    }

    [Fact]
    public void MultiTypeImportResolvesTextureGroupInfoAndGlobalScriptsReferences()
    {
        using var source = GameMakerData.CreateNew2026LTS();
        var tex = new GameMakerEmbeddedTexture { Name = new GameMakerString("Texture 0") };
        using (var img = new MagickImage(MagickColors.Red, 16, 16))
        {
            tex.TextureData.Image = GMImage.FromMagickImage(img).ConvertToPng();
        }
        source.EmbeddedTextures.Add(tex);
        var tpi = new GameMakerTexturePageItem
        {
            Name = new GameMakerString("PageItem 0"),
            TexturePage = tex,
            SourceWidth = 16,
            SourceHeight = 16,
            TargetWidth = 16,
            TargetHeight = 16,
            BoundingWidth = 16,
            BoundingHeight = 16
        };
        source.TexturePageItems.Add(tpi);
        var sprite = new GameMakerSprite
        {
            Name = source.Strings.MakeString("spr_tg_new"),
            Width = 16,
            Height = 16
        };
        sprite.Textures.Add(new GameMakerSprite.TextureEntry { Texture = tpi });
        source.Sprites.Add(sprite);

        var tgin = new GameMakerTextureGroupInfo { Name = source.Strings.MakeString("tg_new") };
        tgin.TexturePages.Add(new GameMakerResourceById<GameMakerEmbeddedTexture, GameMakerChunkTXTR>(tex));
        tgin.Sprites.Add(new GameMakerResourceById<GameMakerSprite, GameMakerChunkSPRT>(sprite));
        source.TextureGroupInfo.Add(tgin);

        var code = new GameMakerCode { Name = source.Strings.MakeString("gml_GlobalScript_init_new") };
        source.Code.Add(code);
        source.CodeLocals.Add(new GameMakerCodeLocals { Name = code.Name });
        source.GlobalInitScripts.Add(new GameMakerGlobalInit { Code = code });

        var exportDir = Path.Combine(_root, "export");
        ResourceExportService.ExportTypes(source, exportDir, "", ["EmbeddedTextures", "Sprites", "TextureGroupInfo", "GlobalScripts"], TestContext.Current.CancellationToken);
        var codeDir = Path.Combine(exportDir, "CodeEntries", "gml_GlobalScript_init_new");
        Directory.CreateDirectory(codeDir);
        File.WriteAllText(Path.Combine(codeDir, "gml_GlobalScript_init_new.gml"), "var probe_init = 1;\n");

        using var target = GameMakerData.CreateNew2026LTS();
        var only = new Dictionary<string, IReadOnlySet<string>>
        {
            ["EmbeddedTextures"] = new HashSet<string> { "texture_0000" },
            ["Sprites"] = new HashSet<string> { "spr_tg_new" },
            ["TextureGroupInfo"] = new HashSet<string> { "tg_new" },
            ["CodeEntries"] = new HashSet<string> { "gml_GlobalScript_init_new" },
            ["GlobalScripts"] = null!
        };
        var results = ResourceImportService.Import(target, exportDir, only, null, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(results, r => r.Kind == ResultKind.Failed);

        var importedTg = target.TextureGroupInfo.ByName("tg_new");
        Assert.NotNull(importedTg);
        Assert.Contains(importedTg.Sprites, s => s.Resource?.Name?.Content == "spr_tg_new");
        Assert.NotEmpty(importedTg.TexturePages);
        Assert.Contains(target.GlobalInitScripts, g => g.Code?.Name?.Content == "gml_GlobalScript_init_new");
    }

    [Fact]
    public async Task UpdateMatchesSafeNameFoldersAndListResourcesRecoversRealNames()
    {
        var baseFile = Path.Combine(_root, "base.win");
        using (var data = GameMakerData.CreateNew2026LTS())
        {
            data.Sprites.Add(new GameMakerSprite { Name = data.Strings.MakeString("spr:odd"), Width = 8, Height = 8 });
            data.GameObjects.Add(new GameMakerGameObject { Name = data.Strings.MakeString("CON") });
            using var output = File.Create(baseFile);
            GameMakerIO.Write(output, data);
        }

        var projectDir = Path.Combine(_root, "project");
        G3MProjectResult exported;
        using (var input = File.OpenRead(baseFile))
        using (var data = GameMakerIO.Read(input))
        {
            exported = G3MProjectService.Export(data, projectDir, baseFile, new G3MProjectOptions { Name = "Test" }, cancellationToken: TestContext.Current.CancellationToken);
        }

        var spriteFolder = ResourceExportService.SafeName("spr:odd");
        var objectFolder = $"{ResourceExportService.SafeName("CON")}__idx0000";
        Assert.NotEqual("spr:odd", spriteFolder);
        Assert.True(Directory.Exists(Path.Combine(projectDir, "sprites", spriteFolder)));
        Assert.True(Directory.Exists(Path.Combine(projectDir, "objects", objectFolder)));

        var opened = await G3MProjectService.OpenAsync(exported.Path, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("spr:odd", opened.Find($"sprites/{spriteFolder}")?.Name);
        Assert.Equal("CON", opened.Find($"objects/{objectFolder}")?.Name);

        using (var input = File.OpenRead(baseFile))
        using (var data = GameMakerIO.Read(input))
        {
            data.Sprites.Clear();
            data.GameObjects.Clear();
            G3MProjectService.Update(data, projectDir, baseFile, new G3MProjectOptions
            {
                Name = "Test",
                Only = new Dictionary<string, IReadOnlySet<string>>
                {
                    ["Sprites"] = new HashSet<string> { "spr:odd" },
                    ["GameObjects"] = new HashSet<string> { "CON" }
                }
            }, cancellationToken: TestContext.Current.CancellationToken);
        }

        Assert.False(Directory.Exists(Path.Combine(projectDir, "sprites", spriteFolder)));
        Assert.False(Directory.Exists(Path.Combine(projectDir, "objects", objectFolder)));
    }

    [Fact]
    public void UpdateRestoresReplacedUnitsWhenLaterMoveFails()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "An exclusive lock blocks moving a folder only on Windows.");
        var baseFile = FixtureCopy("data-2026.win");
        var projectDir = Path.Combine(_root, "project");
        using (var input = File.OpenRead(baseFile))
        using (var data = GameMakerIO.Read(input))
        {
            G3MProjectService.Export(data, projectDir, baseFile, new G3MProjectOptions { Name = "Test" }, cancellationToken: TestContext.Current.CancellationToken);
        }

        var objFile = Path.Combine(projectDir, "objects", "obj_probe__idx0000", "object.json");
        var roomFile = Path.Combine(projectDir, "rooms", "rm_probe", "room.json");
        var originalObjBytes = File.ReadAllBytes(objFile);
        var originalRoomBytes = File.ReadAllBytes(roomFile);

        using (var input = File.OpenRead(baseFile))
        using (var data = GameMakerIO.Read(input))
        {
            data.GameObjects.ByName("obj_probe").Depth = 99;
            data.Rooms.ByName("rm_probe").Speed = 120;

            // Lock room.json exclusively so moving rooms/rm_probe fails after objects/obj_probe__idx0000 was already replaced.
            using var lockStream = new FileStream(roomFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.ThrowsAny<IOException>(() => G3MProjectService.Update(data, projectDir, baseFile, new G3MProjectOptions
            {
                Name = "Test",
                Only = new Dictionary<string, IReadOnlySet<string>>
                {
                    ["GameObjects"] = new HashSet<string> { "obj_probe" },
                    ["Rooms"] = new HashSet<string> { "rm_probe" }
                }
            }, cancellationToken: TestContext.Current.CancellationToken));
        }

        Assert.Equal(originalObjBytes, File.ReadAllBytes(objFile));
        Assert.Equal(originalRoomBytes, File.ReadAllBytes(roomFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(projectDir, "objects"), "*.old-*"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(projectDir, "*.old-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void BuildStagesAudioGroupsAndLeavesExistingGroupUntouchedOnFailure()
    {
        var baseDir = Path.Combine(_root, "base");
        var outDir = Path.Combine(_root, "out");
        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(outDir);

        var baseFile = Path.Combine(baseDir, "data.win");
        var originalGroupBytes = MakeAudioGroupBytes([1, 2, 3, 4], [5, 6, 7, 8]);
        File.WriteAllBytes(Path.Combine(baseDir, "audiogroup1.dat"), originalGroupBytes);

        var sentinelOutGroupBytes = MakeAudioGroupBytes([9, 9, 9], [7, 7, 7]);
        var outGroupPath = Path.Combine(outDir, "audiogroup1.dat");
        File.WriteAllBytes(outGroupPath, sentinelOutGroupBytes);

        using (var data = GameMakerData.CreateNew2026LTS())
        {
            data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
            var extGroup = new GameMakerAudioGroup { Name = data.Strings.MakeString("group1"), Path = data.Strings.MakeString("audiogroup1.dat") };
            data.AudioGroups.Add(extGroup);
            data.Sounds.Add(new GameMakerSound
            {
                Name = data.Strings.MakeString("snd_ext"),
                File = data.Strings.MakeString("snd_ext.ogg"),
                Type = data.Strings.MakeString(".ogg"),
                AudioGroup = extGroup,
                GroupID = 1,
                AudioID = 1,
                Flags = GameMakerSound.AudioEntryFlags.Regular | GameMakerSound.AudioEntryFlags.IsCompressed
            });
            var code = new GameMakerCode { Name = data.Strings.MakeString("gml_GlobalScript_probe") };
            data.Code.Add(code);
            data.CodeLocals.Add(new GameMakerCodeLocals { Name = code.Name });
            using var stream = File.Create(baseFile);
            GameMakerIO.Write(stream, data);
        }

        var projectDir = Path.Combine(_root, "project");
        G3MProjectResult exported;
        using (var input = File.OpenRead(baseFile))
        using (var data = GameMakerIO.Read(input))
        {
            exported = G3MProjectService.Export(data, projectDir, baseFile, new G3MProjectOptions { Name = "Test" }, cancellationToken: TestContext.Current.CancellationToken);
        }

        byte[] replacementAudio = [42, 43, 44, 45, 46];
        File.WriteAllBytes(Path.Combine(projectDir, "sounds", "snd_ext", "snd_ext.ogg"), replacementAudio);
        var codeFile = Path.Combine(projectDir, "code", "gml_GlobalScript_probe", "gml_GlobalScript_probe.gml");
        File.WriteAllText(codeFile, "var broken = (;");

        var outDataPath = Path.Combine(outDir, "data.win");
        Assert.Throws<ProjectException>(() => G3MProjectService.Build(exported.Path, baseFile, outDataPath));
        Assert.False(File.Exists(outDataPath));
        Assert.Equal(sentinelOutGroupBytes, File.ReadAllBytes(outGroupPath));

        File.WriteAllText(codeFile, "var ok = 1;\n");
        G3MProjectService.Build(exported.Path, baseFile, outDataPath);
        Assert.True(File.Exists(outDataPath));
        Assert.Equal([[9, 9, 9], replacementAudio], ReadAudioGroupEntries(outGroupPath));
    }

    [Fact]
    public void RepackFailureInBatchRunRollsBackRawBgraPagesSoDataRemainsSaveable()
    {
        var spritesDir = Path.Combine(_root, "Sprites");
        var goodDir = Path.Combine(spritesDir, "spr_aaa_good");
        var badDir = Path.Combine(spritesDir, "spr_zzz_bad");
        Directory.CreateDirectory(goodDir);
        Directory.CreateDirectory(badDir);

        // Two 2048x16 whole-page frames force two separate pages so page 0 starts encoding before page 1 fails.
        File.WriteAllBytes(Path.Combine(goodDir, "spr_aaa_good_0.png"), MakePng(2048, 16, MagickColors.Red));
        File.WriteAllText(Path.Combine(goodDir, "spr_aaa_good.json"), """{"name":"spr_aaa_good","width":2048,"height":16}""");

        File.WriteAllBytes(Path.Combine(badDir, "spr_zzz_bad_0.png"), MakePng(2048, 16, MagickColors.Blue));
        File.WriteAllText(Path.Combine(badDir, "spr_zzz_bad.json"), """{"name":"spr_zzz_bad","width":2048,"height":16,"collisionMasks":[{"width":1,"height":1,"data":"not-valid-base64!!!"}]}""");

        using var data = GameMakerData.CreateNew2026LTS();
        var initialTextures = data.EmbeddedTextures.Count;
        var initialTpis = data.TexturePageItems.Count;
        var initialSprites = data.Sprites.Count;

        var results = ResourceImportService.Import("Sprites", data, spritesDir, null, TestContext.Current.CancellationToken);
        Assert.Contains(results, r => r.Kind == ResultKind.Failed);
        Assert.Equal(initialTextures, data.EmbeddedTextures.Count);
        Assert.Equal(initialTpis, data.TexturePageItems.Count);
        Assert.Equal(initialSprites, data.Sprites.Count);

        using MemoryStream ms = new();
        GameMakerIO.Write(ms, data);
        Assert.True(ms.Length > 0);
    }

    [Fact]
    public void ImportTilesetsStoresUpdatedPixelsForExistingTileset()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        var oldTex = new GameMakerEmbeddedTexture { Name = new GameMakerString("Texture 0") };
        using (var red = new MagickImage(MagickColors.Red, 16, 16))
        {
            oldTex.TextureData.Image = GMImage.FromMagickImage(red).ConvertToPng();
        }
        data.EmbeddedTextures.Add(oldTex);
        var oldTpi = new GameMakerTexturePageItem
        {
            Name = new GameMakerString("PageItem 0"),
            TexturePage = oldTex,
            SourceWidth = 16,
            SourceHeight = 16,
            TargetWidth = 16,
            TargetHeight = 16,
            BoundingWidth = 16,
            BoundingHeight = 16
        };
        data.TexturePageItems.Add(oldTpi);
        data.Backgrounds.Add(new GameMakerBackground
        {
            Name = data.Strings.MakeString("ts_edit"),
            Texture = oldTpi,
            GMS2TileWidth = 16,
            GMS2TileHeight = 16,
            GMS2TileColumns = 1,
            GMS2TileCount = 1
        });

        var tilesetsDir = Path.Combine(_root, "Tilesets");
        Directory.CreateDirectory(tilesetsDir);
        File.WriteAllBytes(Path.Combine(tilesetsDir, "ts_edit.png"), MakePng(32, 16, MagickColors.Blue));
        File.WriteAllText(Path.Combine(tilesetsDir, "ts_edit.json"), """{"name":"ts_edit","gms2TileWidth":16,"gms2TileHeight":16,"gms2TileColumns":2,"gms2TileCount":2}""");

        var results = ResourceImportService.Import("Tilesets", data, tilesetsDir, null, TestContext.Current.CancellationToken);
        Assert.Equal(ResultKind.Written, Assert.Single(results).Kind);

        var imported = data.Backgrounds.ByName("ts_edit");
        Assert.NotNull(imported?.Texture);
        Assert.NotSame(oldTpi, imported.Texture);
        using var worker = new TextureWorker();
        using var extracted = worker.GetTextureFor(imported.Texture, "ts_edit");
        Assert.Equal(32u, extracted.Width);
        Assert.Equal(16u, extracted.Height);
        var pixel = extracted.GetPixels().GetPixel(0, 0).ToColor();
        Assert.Equal(0, pixel.R);
        Assert.Equal(0, pixel.G);
        Assert.Equal(255, pixel.B);
    }

    [Fact]
    public void ImportRoomsReadsHighBitTileDataAndUnsignedFields()
    {
        var roomsDir = Path.Combine(_root, "Rooms");
        var roomDir = Path.Combine(roomsDir, "rm_highbit");
        Directory.CreateDirectory(roomDir);
        File.WriteAllText(Path.Combine(roomDir, "room.json"), """
        {
            "name": "rm_highbit",
            "width": 640,
            "height": 480,
            "flags": 2147483649,
            "instanceCreationOrderIDs": [2147483648],
            "layers": [
                {
                    "layerName": "Tiles_1",
                    "layerId": 1,
                    "layerType": 4,
                    "layerDepth": 0,
                    "tilesX": 3,
                    "tilesY": 1,
                    "tileData": [[2147483648, 2147483649, 4294967295]]
                }
            ]
        }
        """);

        using var data = GameMakerData.CreateNew2026LTS();
        var results = ResourceImportService.Import("Rooms", data, roomsDir, null, TestContext.Current.CancellationToken);
        Assert.Equal(ResultKind.Written, Assert.Single(results).Kind);

        var room = data.Rooms.ByName("rm_highbit");
        Assert.NotNull(room);
        Assert.Equal((GameMakerRoom.RoomEntryFlags)0x80000001u, room.Flags);
        Assert.Equal([0x80000000u], room.InstanceCreationOrderIDs.InstanceIDs);
        var tilesLayer = Assert.IsType<GameMakerRoom.Layer.LayerTilesData>(Assert.Single(room.Layers).Data);
        Assert.Equal([0x80000000u, 0x80000001u, 0xFFFFFFFFu], tilesLayer.TileData[0]);
    }

    [Fact]
    public void ImportSpritesPlacesOversizedFrameOnExactSizedPage()
    {
        var spritesDir = Path.Combine(_root, "Sprites");
        var spriteDir = Path.Combine(spritesDir, "spr_oversized");
        Directory.CreateDirectory(spriteDir);
        File.WriteAllBytes(Path.Combine(spriteDir, "spr_oversized_0.png"), MakePng(2100, 64, MagickColors.Lime));
        File.WriteAllText(Path.Combine(spriteDir, "spr_oversized.json"), """{"name":"spr_oversized","width":2100,"height":64}""");

        using var data = GameMakerData.CreateNew2026LTS();
        var results = ResourceImportService.Import("Sprites", data, spritesDir, null, TestContext.Current.CancellationToken);
        Assert.Equal(ResultKind.Written, Assert.Single(results).Kind);

        var sprite = data.Sprites.ByName("spr_oversized");
        Assert.NotNull(sprite);
        var tpi = Assert.Single(sprite.Textures)?.Texture;
        Assert.NotNull(tpi);
        Assert.Equal(2100, tpi.SourceWidth);
        Assert.Equal(64, tpi.SourceHeight);
        Assert.Equal(GMImage.ImageFormat.Png, tpi.TexturePage.TextureData.Image.Format);
        Assert.Equal(2100, tpi.TexturePage.TextureData.Width);
        Assert.Equal(64, tpi.TexturePage.TextureData.Height);

        using MemoryStream ms = new();
        GameMakerIO.Write(ms, data);
        Assert.True(ms.Length > 0);
    }
}
