using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.Modding.Merging;
using G3MLib.Modding.Patching;
using G3MLib.Modding.Resources;

namespace G3MLib.Tests;

public sealed class RoomLayerPatchTests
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

    private static string RoomJson(GameMakerData data, string roomName)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
            ResourceExportService.WriteRoomJson(data, data.Rooms.Single(r => r.Name.Content == roomName), w);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // Non-LTS 2024.14 has every asset layer list: sequences, particle systems and text items.
    private static GameMakerData NewData(bool lts)
    {
        var data = GameMakerData.CreateNew2026LTS();
        if (!lts)
            data.SetGMS2Version(2024, 14, 0, 0, isLTS: false);
        GameMakerSprite sprite = new()
        {
            Name = data.Strings.MakeString("spr_probe"),
            Width = 4,
            Height = 4,
            MarginRight = 3,
            MarginBottom = 3,
            Textures = []
        };
        sprite.CollisionMasks.Add(new GameMakerSprite.MaskEntry { Data = new byte[4] });
        data.Sprites.Add(sprite);
        // The reader tells the font layout of a version by its glyphs, so the font needs one.
        GameMakerFont font = new() { Name = data.Strings.MakeString("fnt_probe"), DisplayName = data.Strings.MakeString("Arial") };
        font.Glyphs.Add(new GameMakerFont.Glyph { Character = 65, SourceWidth = 5, SourceHeight = 7, Shift = 6 });
        data.Fonts.Add(font);
        data.Sequences.Add(new GameMakerSequence { Name = data.Strings.MakeString("seq_probe"), BroadcastMessages = [], Moments = [], Tracks = [], FunctionIDs = [] });
        data.ParticleSystems.Add(new GameMakerParticleSystem { Name = data.Strings.MakeString("ps_probe"), Emitters = [] });
        return data;
    }

    private static GameMakerRoom.Layer.LayerAssetsData EmptyAssets(GameMakerData data) => new()
    {
        LegacyTiles = [],
        Sprites = [],
        Sequences = [],
        ParticleSystems = data.IsNonLTSVersionAtLeast(2023, 2) ? [] : null,
        TextItems = []
    };

    private static GameMakerRoom.Layer EffectLayer(GameMakerData data, uint id)
    {
        GameMakerSimpleList<GameMakerRoom.EffectProperty> properties =
        [
            new() { Kind = GameMakerRoom.EffectProperty.PropertyType.Real, Name = data.Strings.MakeString("g_Intensity"), Value = data.Strings.MakeString("0.5") },
            new() { Kind = GameMakerRoom.EffectProperty.PropertyType.Color, Name = data.Strings.MakeString("g_TintCol"), Value = data.Strings.MakeString("#FF0000FF") }
        ];
        var type = data.Strings.MakeString("_filter_tintfilter");
        return new GameMakerRoom.Layer
        {
            LayerName = data.Strings.MakeString("Effect_1"),
            LayerId = id,
            LayerType = GameMakerRoom.LayerType.Effect,
            EffectEnabled = true,
            EffectType = type,
            EffectProperties = properties,
            Data = new GameMakerRoom.Layer.LayerEffectData { EffectType = type, Properties = properties }
        };
    }

    private static GameMakerRoom.Layer AssetLayer(GameMakerData data, uint id, string name, GameMakerRoom.Layer.LayerAssetsData assets) => new()
    {
        LayerName = data.Strings.MakeString(name),
        LayerId = id,
        LayerType = GameMakerRoom.LayerType.Assets,
        Data = assets
    };

    private static GameMakerRoom.Layer FullAssetLayer(GameMakerData data, uint id)
    {
        var assets = EmptyAssets(data);
        assets.Sprites.Add(new GameMakerRoom.SpriteInstance { Name = data.Strings.MakeString("graphic_1"), Sprite = data.Sprites[0], X = 3, Y = 4 });
        assets.Sequences.Add(new GameMakerRoom.SequenceInstance { Name = data.Strings.MakeString("graphic_2"), Sequence = data.Sequences[0], X = 5, Y = 6, ScaleX = 1, ScaleY = 2, Color = 0xFF00FF00, AnimationSpeed = 1.5f, FrameIndex = 2, Rotation = 90 });
        assets.ParticleSystems?.Add(new GameMakerRoom.ParticleSystemInstance { Name = data.Strings.MakeString("particle_1"), InstanceID = 8388700, ParticleSystem = data.ParticleSystems[0], X = 7, Y = 8, ScaleX = 1, ScaleY = 1, Color = 0xFFFFFFFF, Rotation = 45 });
        assets.TextItems.Add(new GameMakerRoom.TextItemInstance { Name = data.Strings.MakeString("textitem_1"), Font = data.Fonts[0], Text = data.Strings.MakeString("Hello"), X = 9, Y = 10, ScaleX = 1, ScaleY = 1, Color = 0xFFFFFFFF, Alignment = 1, CharSpacing = 2, LineSpacing = 3, FrameWidth = 64, FrameHeight = 32, Wrap = true, ParagraphSpacing = 4, WrapMode = (GameMakerSequence.TextKeyframes.WrapMode)1, Origin = (GameMakerSequence.TextKeyframes.Origin)2 });
        return AssetLayer(data, id, "Assets_1", assets);
    }

    private static async Task<GameMakerData> CreateAndApplyAsync(string directory, string original, string modified, Action<ZipArchive>? editPatch = null)
    {
        var patch = Path.Combine(directory, "rooms.g3mpatch");
        var created = await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        if (editPatch != null)
        {
            using var archive = ZipFile.Open(patch, ZipArchiveMode.Update);
            editPatch(archive);
        }
        var output = Path.Combine(directory, "applied.win");
        var result = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        return Read(output);
    }

    [Fact]
    public async Task NewRoomAndInstanceCodeSurvivesPatchWithoutALocalsTable()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-roomcode-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            var modified = Path.Combine(directory, "modified.win");
            using (var data = NewData(lts: false))
            {
                data.GameObjects.Add(new GameMakerGameObject { Name = data.Strings.MakeString("obj_probe") });
                Write(original, data);
            }
            using (var data = Read(original))
            {
                Assert.Null(data.CodeLocals);
                GameMakerCode AddCode(string name)
                {
                    var code = new GameMakerCode { Name = data.Strings.MakeString(name) };
                    data.Code.Add(code);
                    return code;
                }

                data.Rooms.Add(new GameMakerRoom
                {
                    Name = data.Strings.MakeString("rm_new"),
                    Caption = data.Strings.MakeString(""),
                    CreationCodeId = AddCode("gml_Room_rm_new_Create")
                });
                var instance = new GameMakerRoom.GameObject
                {
                    InstanceID = 100500,
                    ObjectDefinition = data.GameObjects.ByName("obj_probe"),
                    CreationCode = AddCode("gml_RoomCC_room0_0_Create"),
                    PreCreateCode = AddCode("gml_RoomCC_room0_0_PreCreate")
                };
                var room = data.Rooms.ByName("room0");
                room.GameObjects.Add(instance);
                room.Layers.Add(new GameMakerRoom.Layer
                {
                    LayerName = data.Strings.MakeString("Instances"), LayerId = 10,
                    LayerType = GameMakerRoom.LayerType.Instances,
                    Data = new GameMakerRoom.Layer.LayerInstancesData { Instances = [instance] }
                });
                Write(modified, data);
            }
            using var applied = await CreateAndApplyAsync(directory, original, modified);
            var added = Assert.Single(applied.Rooms.ByName("room0").GameObjects);
            Assert.Same(applied.Code.Single(c => c.Name.Content == "gml_Room_rm_new_Create"), applied.Rooms.ByName("rm_new").CreationCodeId);
            Assert.Same(applied.Code.Single(c => c.Name.Content == "gml_RoomCC_room0_0_Create"), added.CreationCode);
            Assert.Same(applied.Code.Single(c => c.Name.Content == "gml_RoomCC_room0_0_PreCreate"), added.PreCreateCode);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewRoomKeepsEffectPropertiesAndAllAssetInstancesThroughCreateApplyAndMerge(bool lts)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-roomlayers-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            var modified = Path.Combine(directory, "modified.win");
            string expected;
            using (var data = NewData(lts))
            {
                Write(original, data);
                var room = new GameMakerRoom { Name = data.Strings.MakeString("rm_new"), Caption = data.Strings.MakeString("") };
                room.Layers.Add(EffectLayer(data, 1));
                room.Layers.Add(FullAssetLayer(data, 2));
                data.Rooms.Add(room);
                Write(modified, data);
            }
            using (var data = Read(modified))
                expected = RoomJson(data, "rm_new");

            using (var applied = await CreateAndApplyAsync(directory, original, modified))
            {
                Assert.Equal(expected, RoomJson(applied, "rm_new"));
                var layers = applied.Rooms.Single(r => r.Name.Content == "rm_new").Layers;
                Assert.Equal(["g_Intensity", "g_TintCol"], layers[0].EffectProperties.Select(p => p.Name.Content));
                Assert.Equal("#FF0000FF", layers[0].EffectProperties[1].Value.Content);
                var assets = layers[1].AssetsData;
                Assert.Same(applied.Sequences[0], Assert.Single(assets.Sequences).Sequence);
                Assert.Equal("Hello", Assert.Single(assets.TextItems).Text.Content);
                Assert.Same(applied.Fonts[0], assets.TextItems[0].Font);
                if (!lts)
                    Assert.Same(applied.ParticleSystems[0], Assert.Single(assets.ParticleSystems).ParticleSystem);
            }

            var merged = Path.Combine(directory, "merged.g3mpatch");
            var mergeResult = await MergeService.MergePatchesAsync(original, [Path.Combine(directory, "rooms.g3mpatch"), Path.Combine(directory, "rooms.g3mpatch")], new MergeOptions { OutputPath = merged }, TestContext.Current.CancellationToken);
            Assert.True(mergeResult.Success, mergeResult.Error);
            var mergedOutput = Path.Combine(directory, "merged.win");
            var mergedApply = await PatchService.ApplyPatchAsync(original, merged, mergedOutput, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(mergedApply.Success, mergedApply.Error);
            using var fromMerge = Read(mergedOutput);
            Assert.Equal(expected, RoomJson(fromMerge, "rm_new"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewRoomWithEmptyAndSpriteOnlyAssetLayersWritesAReadableFile(bool lts)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-roomassets-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            var modified = Path.Combine(directory, "modified.win");
            using (var data = NewData(lts))
            {
                Write(original, data);
                var room = new GameMakerRoom { Name = data.Strings.MakeString("rm_assets"), Caption = data.Strings.MakeString("") };
                room.Layers.Add(AssetLayer(data, 1, "Empty", EmptyAssets(data)));
                var sprites = EmptyAssets(data);
                sprites.Sprites.Add(new GameMakerRoom.SpriteInstance { Name = data.Strings.MakeString("graphic_1"), Sprite = data.Sprites[0] });
                room.Layers.Add(AssetLayer(data, 2, "Sprites", sprites));
                data.Rooms.Add(room);
                Write(modified, data);
            }

            // Strip the asset lists, as a patch from an older version has them, so import builds them for the version itself.
            using var applied = await CreateAndApplyAsync(directory, original, modified, archive => EditRoomJson(archive, "rm_assets", layer =>
            {
                if (layer["assetsData"] is JsonObject assets)
                {
                    assets.Remove("sequences");
                    assets.Remove("particleSystems");
                    assets.Remove("textItems");
                }
            }));
            var layers = applied.Rooms.Single(r => r.Name.Content == "rm_assets").Layers;
            Assert.Empty(layers[0].AssetsData.Sprites);
            Assert.Equal("spr_probe", Assert.Single(layers[1].AssetsData.Sprites).Sprite.Name.Content);
            Assert.Empty(layers[1].AssetsData.TextItems);
            Assert.Empty(layers[1].AssetsData.ParticleSystems);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ARoomJsonWithoutTheNewFieldsStillCarriesThemOverFromTheExistingRoom()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-roomcarry-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            var modified = Path.Combine(directory, "modified.win");
            string expected;
            using (var data = NewData(lts: false))
            {
                var room = data.Rooms[0];
                room.Layers.Add(EffectLayer(data, 1));
                room.Layers.Add(FullAssetLayer(data, 2));
                Write(original, data);
                room.Width++;
                Write(modified, data);
            }
            using (var data = Read(modified))
                expected = RoomJson(data, "room0");

            using var applied = await CreateAndApplyAsync(directory, original, modified, archive => EditRoomJson(archive, "room0", layer =>
            {
                layer.Remove("effectProperties");
                if (layer["effectType"] == null)
                    layer["effectType"] = "";
                if (layer["assetsData"] is JsonObject assets)
                {
                    assets.Remove("sequences");
                    assets.Remove("nineSlices");
                    assets.Remove("particleSystems");
                    assets.Remove("textItems");
                }
            }));
            Assert.Equal(expected, RoomJson(applied, "room0"));
            Assert.Equal(2, applied.Rooms[0].Layers[0].EffectProperties.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void EditRoomJson(ZipArchive archive, string roomName, Action<JsonObject> editLayer)
    {
        var entry = archive.Entries.Single(e => e.FullName.EndsWith($"Rooms/{roomName}/room.json", StringComparison.Ordinal));
        JsonObject room;
        using (var stream = entry.Open())
            room = JsonNode.Parse(stream).AsObject();
        foreach (var layer in room["layers"].AsArray())
            editLayer(layer.AsObject());
        var name = entry.FullName;
        entry.Delete();
        using var output = archive.CreateEntry(name).Open();
        using var writer = new Utf8JsonWriter(output);
        room.WriteTo(writer);
    }

    // Two patches made from the same file give their new instances the same ids.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstancesThatTwoPatchesAddToDifferentRoomsGetDistinctIds(bool merge)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-roomids-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = NewData(lts: false))
            {
                data.GameObjects.Add(new GameMakerGameObject { Name = data.Strings.MakeString("obj_probe") });
                data.Rooms.Add(new GameMakerRoom { Name = data.Strings.MakeString("rm_b"), Caption = data.Strings.MakeString("") });
                Write(original, data);
            }
            var patches = new List<string>();
            foreach (var roomName in new[] { "room0", "rm_b" })
            {
                var modified = Path.Combine(directory, roomName + ".win");
                using (var data = Read(original))
                {
                    var room = data.Rooms.ByName(roomName);
                    var instance = new GameMakerRoom.GameObject { InstanceID = 100500, ObjectDefinition = data.GameObjects.ByName("obj_probe"), ScaleX = 1, ScaleY = 1, Color = 0xFFFFFFFF };
                    room.GameObjects.Add(instance);
                    room.InstanceCreationOrderIDs ??= new GameMakerRoom.InstanceIDList();
                    room.InstanceCreationOrderIDs.InstanceIDs.Add(100500);
                    var instances = new GameMakerRoom.Layer.LayerInstancesData();
                    instances.Instances.Add(instance);
                    room.Layers.Add(new GameMakerRoom.Layer { LayerName = data.Strings.MakeString("Instances"), LayerId = 10, LayerType = GameMakerRoom.LayerType.Instances, Data = instances });
                    var assets = EmptyAssets(data);
                    assets.ParticleSystems.Add(new GameMakerRoom.ParticleSystemInstance { Name = data.Strings.MakeString("particle_1"), InstanceID = 8388700, ParticleSystem = data.ParticleSystems[0], ScaleX = 1, ScaleY = 1, Color = 0xFFFFFFFF });
                    room.Layers.Add(AssetLayer(data, 11, "Assets_1", assets));
                    data.GeneralInfo.LastObj = 100501;
                    data.LastParticleSystemInstanceID = 8388700;
                    Write(modified, data);
                }
                var patch = Path.Combine(directory, roomName + ".g3mpatch");
                var created = await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(created.Success, created.Error);
                patches.Add(patch);
            }

            var output = Path.Combine(directory, "out.win");
            if (merge)
            {
                var merged = await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output }, TestContext.Current.CancellationToken);
                Assert.True(merged.Success, merged.Error);
            }
            else
            {
                var first = Path.Combine(directory, "first.win");
                Assert.True((await PatchService.ApplyPatchAsync(original, patches[0], first, cancellationToken: TestContext.Current.CancellationToken)).Success);
                var applied = await PatchService.ApplyPatchAsync(first, patches[1], output, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(applied.Success, applied.Error);
            }

            using var result = Read(output);
            var objects = result.Rooms.SelectMany(r => r.GameObjects).ToList();
            Assert.Equal(2, objects.Count);
            Assert.Equal(2, objects.Select(o => o.InstanceID).Distinct().Count());
            Assert.True(result.GeneralInfo.LastObj > objects.Max(o => o.InstanceID));
            var other = result.Rooms.ByName("rm_b");
            Assert.Equal(other.GameObjects[0].InstanceID, Assert.Single(other.InstanceCreationOrderIDs.InstanceIDs));
            Assert.Same(other.GameObjects[0], Assert.Single(other.Layers.Single(l => l.LayerType == GameMakerRoom.LayerType.Instances).InstancesData.Instances));
            var particles = result.Rooms.SelectMany(r => r.Layers).Where(l => l.LayerType == GameMakerRoom.LayerType.Assets).SelectMany(l => l.AssetsData.ParticleSystems).ToList();
            Assert.Equal(2, particles.Select(p => p.InstanceID).Distinct().Count());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
