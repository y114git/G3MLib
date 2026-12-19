using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.DataFile.Util;
using G3MLib.Modding.Caching;
using G3MLib.Modding.Diffing;
using G3MLib.Modding.Patching;
using G3MLib.Modding.Resources;
using ImageMagick;

namespace G3MLib.Tests;

// Pictures and audio kept next to a data file may be missing; a compare or a patch must say so instead of guessing.
public sealed class ContentCheckTests
{
    private static GameMakerData Read(string path)
    {
        using var stream = File.OpenRead(path);
        return GameMakerIO.Read(stream);
    }

    private static void Write(string path, GameMakerData data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        GameMakerIO.Write(stream, data);
    }

    // An 8 by 4 page: the left half in one color, the right half in another.
    private static GameMakerEmbeddedTexture.TexData Page(MagickColor left, MagickColor right)
    {
        using var image = new MagickImage(right, 8, 4);
        using var half = new MagickImage(left, 4, 4);
        image.Composite(half, 0, 0, CompositeOperator.Over);
        return new GameMakerEmbeddedTexture.TexData { Image = GMImage.FromMagickImage(image).ConvertToPng() };
    }

    private static GameMakerTexturePageItem Item(GameMakerData data, GameMakerEmbeddedTexture page, ushort x)
    {
        var item = new GameMakerTexturePageItem { TexturePage = page, SourceX = x, SourceWidth = 4, SourceHeight = 4, TargetWidth = 4, TargetHeight = 4, BoundingWidth = 4, BoundingHeight = 4 };
        data.TexturePageItems.Add(item);
        return item;
    }

    private static GameMakerData WithPage()
    {
        var data = GameMakerData.CreateNew2026LTS();
        data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = Page(MagickColors.Red, MagickColors.Blue), TextureWidth = 8, TextureHeight = 4 });
        return data;
    }

    private static void AddSprite(GameMakerData data, string name, ushort x)
    {
        var sprite = new GameMakerSprite { Name = data.Strings.MakeString(name), Width = 4, Height = 4 };
        sprite.Textures.Add(new GameMakerSprite.TextureEntry { Texture = Item(data, data.EmbeddedTextures[0], x) });
        data.Sprites.Add(sprite);
    }

    private static void AddBackground(GameMakerData data, string name, ushort x) =>
        data.Backgrounds.Add(new GameMakerBackground { Name = data.Strings.MakeString(name), Texture = Item(data, data.EmbeddedTextures[0], x), GMS2TileCount = 0, GMS2ItemsPerTileCount = 0, GMS2TileWidth = 4, GMS2TileHeight = 4, GMS2TileColumns = 1 });

    // A page the data file keeps in a texture group file that is not there.
    private static GameMakerEmbeddedTexture MissingPage(GameMakerData data)
    {
        var page = new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 1"), TextureExternal = true, TextureData = null!, TextureWidth = 8, TextureHeight = 4, IndexInGroup = 1, ExternalBlockSize = 100 };
        data.EmbeddedTextures.Add(page);
        return page;
    }

    [Fact]
    public void HashAllWithContentGivesTheSameHashesAsHashAll()
    {
        using var data = Read(Path.Combine(AppContext.BaseDirectory, "Fixtures", "data-2026.win"));
        Assert.Equal(ResourceHashService.HashAll(data), ResourceHashService.HashAllWithContent(data).Hashes);
    }

    [Fact]
    public async Task ASpriteWhosePagesCannotBeReadIsNotComparedUnlessTheRestOfItChanged()
    {
        using var dir = new TempDirectory();
        var first = Path.Combine(dir.Path, "v1", "data.win");
        var second = Path.Combine(dir.Path, "v2", "data.win");
        using (var data = WithPage())
        {
            AddSprite(data, "spr_same", 0);
            AddSprite(data, "spr_moved", 4);
            Write(first, data);
        }
        using (var data = Read(first))
        {
            var page = MissingPage(data);
            foreach (var sprite in data.Sprites)
            {
                sprite.Textures[0].Texture.TexturePage = page;
            }
            data.Sprites.ByName("spr_moved").OriginX = 2;
            Write(second, data);
        }

        var report = Path.Combine(dir.Path, "diff.md");
        var result = await DiffService.CompareAsync(first, second, report, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var sprites = result.ByType!["Sprites"];
        Assert.Equal((1, 1), (sprites.Changed, sprites.NotCompared));
        Assert.Equal(1, result.TotalNotCompared);
        Assert.Contains(result.Warnings, w => w.Contains("not compared", StringComparison.Ordinal));
        var text = await File.ReadAllTextAsync(report, TestContext.Current.CancellationToken);
        Assert.Contains("- `spr_same`: pictures could not be read in File 2", text, StringComparison.Ordinal);
        Assert.Contains("| Not compared | 1 |", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABackgroundRepaintedInPlaceIsAChangeThePatchCarriesAndOneOnlyMovedIsNot()
    {
        using var dir = new TempDirectory();
        var original = Path.Combine(dir.Path, "original.win");
        var repainted = Path.Combine(dir.Path, "repainted.win");
        var moved = Path.Combine(dir.Path, "moved.win");
        using (var data = WithPage())
        {
            AddBackground(data, "bg_red", 0);
            Write(original, data);
        }
        using (var data = Read(original))
        {
            data.EmbeddedTextures[0].TextureData = Page(MagickColors.Green, MagickColors.Blue);
            Write(repainted, data);
        }
        using (var data = Read(original))
        {
            data.EmbeddedTextures[0].TextureData = Page(MagickColors.Blue, MagickColors.Red);
            data.Backgrounds[0].Texture.SourceX = 4;
            Write(moved, data);
        }

        var ct = TestContext.Current.CancellationToken;
        var paintedDiff = await DiffService.CompareAsync(original, repainted, Path.Combine(dir.Path, "painted.md"), cancellationToken: ct);
        Assert.Equal(1, paintedDiff.ByType!["Backgrounds"].Changed);
        var movedDiff = await DiffService.CompareAsync(original, moved, Path.Combine(dir.Path, "moved.md"), cancellationToken: ct);
        Assert.False(movedDiff.ByType!.ContainsKey("Backgrounds"));

        var patch = Path.Combine(dir.Path, "paint.g3mpatch");
        Assert.True((await PatchService.CreatePatchAsync(original, repainted, patch, cancellationToken: ct)).Success);
        var applied = Path.Combine(dir.Path, "applied.win");
        var apply = await PatchService.ApplyPatchAsync(original, patch, applied, cancellationToken: ct);
        Assert.True(apply.Success, apply.Error);
        using var expected = Read(repainted);
        using var actual = Read(applied);
        Assert.Equal(ResourceHashService.HashAllWithContent(expected).Content["Backgrounds"]["bg_red"].Parts, ResourceHashService.HashAllWithContent(actual).Content["Backgrounds"]["bg_red"].Parts);
    }

    // The tester's case: the modified data file was copied away from its texture group folder, and one sprite was edited.
    [Fact]
    public async Task APatchCarriesOnlyRealChangesOfSpritesWhosePicturesItCannotReadAndSaysSo()
    {
        using var dir = new TempDirectory();
        var original = Path.Combine(dir.Path, "v1", "data.win");
        var modified = Path.Combine(dir.Path, "v2", "data.win");
        using (var data = GameMakerData.CreateNew2026LTS())
        {
            var group = new GameMakerTextureGroupInfo { Name = data.Strings.MakeString("grp"), Directory = data.Strings.MakeString("tex/"), Extension = data.Strings.MakeString(".yytex") };
            var page = new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureExternal = true, TextureData = Page(MagickColors.Red, MagickColors.Blue), TextureWidth = 8, TextureHeight = 4, IndexInGroup = 0, TextureInfo = group };
            data.EmbeddedTextures.Add(page);
            group.TexturePages.Add(new GameMakerResourceById<GameMakerEmbeddedTexture, GameMakerChunkTXTR>(page));
            data.TextureGroupInfo.Add(group);
            AddSprite(data, "spr_a", 0);
            AddSprite(data, "spr_b", 4);
            page.SaveExternalTexture(Path.Combine(dir.Path, "v1"));
            Write(original, data);
        }
        using (var data = Read(original))
        {
            data.Sprites.ByName("spr_a").OriginX = 3;
            Write(modified, data);
        }

        var ct = TestContext.Current.CancellationToken;
        using (var before = Read(original))
        {
            Assert.All(ResourceHashService.HashAllWithContent(before).Content["Sprites"].Values, c => Assert.Null(c.Unread));
        }
        var patch = Path.Combine(dir.Path, "mod.g3mpatch");
        var created = await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: ct);
        Assert.True(created.Success, created.Error);
        Assert.Contains(created.Warnings, w => w.Contains("without their pictures", StringComparison.Ordinal) && w.Contains("Sprites/spr_a", StringComparison.Ordinal));
        Assert.DoesNotContain(created.Warnings, w => w.Contains("spr_b", StringComparison.Ordinal));
        Assert.Contains(created.Warnings, w => w.Contains("pictures or audio of 1 other resource(s)", StringComparison.Ordinal));

        var applied = Path.Combine(dir.Path, "v1", "applied.win");
        var apply = await PatchService.ApplyPatchAsync(original, patch, applied, cancellationToken: ct);
        Assert.True(apply.Success, apply.Error);
        using var expected = Read(original);
        using var actual = Read(applied);
        Assert.Equal(3, actual.Sprites.ByName("spr_a").OriginX);
        var originalSprites = ResourceHashService.HashAllWithContent(expected).Content["Sprites"];
        var appliedSprites = ResourceHashService.HashAllWithContent(actual).Content["Sprites"];
        Assert.All(originalSprites, pair => Assert.Equal(pair.Value.Parts, appliedSprites[pair.Key].Parts));
    }

    [Fact]
    public async Task AStreamedSoundIsComparedByItsFileAndAMissingFileLeavesItNotComparedAndTheCacheOutOfDate()
    {
        using var dir = new TempDirectory();
        var first = Path.Combine(dir.Path, "v1", "data.win");
        var second = Path.Combine(dir.Path, "v2", "data.win");
        using (var data = GameMakerData.CreateNew2026LTS())
        {
            data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
            data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("mus_a"), Type = data.Strings.MakeString(".ogg"), File = data.Strings.MakeString("mus_a.ogg"), AudioID = -1, Flags = GameMakerSound.AudioEntryFlags.Regular, AudioGroup = data.AudioGroups[0] });
            Write(first, data);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.Copy(first, second);
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllBytesAsync(Path.Combine(dir.Path, "v1", "mus_a.ogg"), [1, 2, 3], ct);
        await File.WriteAllBytesAsync(Path.Combine(dir.Path, "v2", "mus_a.ogg"), [4, 5, 6], ct);
        var cache = G3MCacheOptions.FromDirectory(Path.Combine(dir.Path, "cache"));

        var report = Path.Combine(dir.Path, "diff.md");
        var changed = await DiffService.CompareAsync(first, second, report, DiffReportMode.Standard, cache, ct);
        Assert.Equal(1, changed.ByType!["Sounds"].Changed);
        Assert.Contains("Pictures and audio kept in files next to them can still differ", await File.ReadAllTextAsync(report, ct), StringComparison.Ordinal);
        Assert.NotNull(G3MCacheService.TryReadDataCache(second, cache));

        File.Delete(Path.Combine(dir.Path, "v2", "mus_a.ogg"));
        Assert.Null(G3MCacheService.TryReadDataCache(second, cache));
        var missing = await DiffService.CompareAsync(first, second, report, DiffReportMode.Standard, cache, ct);
        Assert.Equal((0, 1), (missing.ByType!["Sounds"].Changed, missing.ByType["Sounds"].NotCompared));
        Assert.Contains("mus_a.ogg` (missing)", await File.ReadAllTextAsync(report, ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFrameMovedOutsideItsReadablePageIsAChange()
    {
        using var dir = new TempDirectory();
        var first = Path.Combine(dir.Path, "first.win");
        var second = Path.Combine(dir.Path, "second.win");
        using (var data = WithPage())
        {
            AddSprite(data, "spr_a", 0);
            Write(first, data);
        }
        using (var data = Read(first))
        {
            data.Sprites[0].Textures[0].Texture.SourceX = 100;
            Write(second, data);
        }
        var result = await DiffService.CompareAsync(first, second, Path.Combine(dir.Path, "diff.md"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal((1, 0), (result.ByType!["Sprites"].Changed, result.ByType["Sprites"].NotCompared));
    }

    // A streamed sound may belong to an audio group and may name its file without .ogg; the game then plays the .ogg file.
    [Fact]
    public async Task AStreamedSoundOfAnAudioGroupIsComparedByItsFileAndTheCacheSeesTheOtherNameAppear()
    {
        using var dir = new TempDirectory();
        var first = Path.Combine(dir.Path, "v1", "data.win");
        var second = Path.Combine(dir.Path, "v2", "data.win");
        using (var data = GameMakerData.CreateNew2026LTS())
        {
            data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
            data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("music") });
            data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("mus_g"), Type = data.Strings.MakeString(".ogg"), File = data.Strings.MakeString("mus_g"), AudioID = -1, GroupID = 1, Flags = GameMakerSound.AudioEntryFlags.Regular, AudioGroup = data.AudioGroups[1] });
            Write(first, data);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.Copy(first, second);
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllBytesAsync(Path.Combine(dir.Path, "v1", "mus_g.ogg"), [1, 2, 3], ct);
        await File.WriteAllBytesAsync(Path.Combine(dir.Path, "v2", "mus_g.ogg"), [4, 5, 6], ct);
        var cache = G3MCacheOptions.FromDirectory(Path.Combine(dir.Path, "cache"));
        var report = Path.Combine(dir.Path, "diff.md");

        var changed = await DiffService.CompareAsync(first, second, report, DiffReportMode.Standard, cache, ct);
        Assert.Equal((1, 0), (changed.ByType!["Sounds"].Changed, changed.ByType["Sounds"].NotCompared));
        Assert.NotNull(G3MCacheService.TryReadDataCache(second, cache));

        // The bare name now exists, so the game plays it instead of mus_g.ogg.
        await File.WriteAllBytesAsync(Path.Combine(dir.Path, "v2", "mus_g"), [1, 2, 3], ct);
        Assert.Null(G3MCacheService.TryReadDataCache(second, cache));
        var same = await DiffService.CompareAsync(first, second, report, DiffReportMode.Standard, cache, ct);
        Assert.False(same.ByType!.ContainsKey("Sounds"));
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("g3mlib-content-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
