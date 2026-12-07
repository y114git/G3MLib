using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.Modding.Patching;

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

    private static GameMakerRoom.Layer AssetLayer(GameMakerData data, uint id, string name, GameMakerRoom.Layer.LayerAssetsData assets) => new()
    {
        LayerName = data.Strings.MakeString(name),
        LayerId = id,
        LayerType = GameMakerRoom.LayerType.Assets,
        Data = assets
    };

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
            Assert.Equal(lts, layers[1].AssetsData.ParticleSystems == null);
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
            room = JsonNode.Parse(stream)!.AsObject();
        foreach (var layer in room["layers"]!.AsArray())
            editLayer(layer!.AsObject());
        var name = entry.FullName;
        entry.Delete();
        using var output = archive.CreateEntry(name).Open();
        using var writer = new Utf8JsonWriter(output);
        room.WriteTo(writer);
    }
}
