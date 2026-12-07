using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.DataFile.Util;
using G3MLib.Modding.Patching;

namespace G3MLib.Tests;

public sealed class ExternalTexturePatchTests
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

    // The picture of an external page is in a texture group file next to the game, which neither side of the patch may have.
    [Fact]
    public async Task APageTheModMovesToATextureGroupFileStaysExternalAfterApply()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-exttex-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 1"), TextureData = new GameMakerEmbeddedTexture.TexData { Image = new GMImage(4, 4).ConvertToPng() }, TextureWidth = 4, TextureHeight = 4 });
                foreach (var page in data.EmbeddedTextures)
                {
                    data.TexturePageItems.Add(new GameMakerTexturePageItem { TexturePage = page, SourceWidth = 4, SourceHeight = 4, TargetWidth = 4, TargetHeight = 4, BoundingWidth = 4, BoundingHeight = 4 });
                }
                Write(original, data);
            }

            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                var page = data.EmbeddedTextures[1];
                page.TextureExternal = true;
                page.TextureWidth = 2048;
                page.TextureHeight = 1024;
                page.IndexInGroup = 3;
                page.ExternalBlockSize = 5000;
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 2"), TextureExternal = true, TextureData = null!, TextureWidth = 512, TextureHeight = 256, IndexInGroup = 4, ExternalBlockSize = 700 });
                data.TexturePageItems.Add(new GameMakerTexturePageItem { TexturePage = data.EmbeddedTextures[2], SourceWidth = 4, SourceHeight = 4, TargetWidth = 4, TargetHeight = 4, BoundingWidth = 4, BoundingHeight = 4 });
                Write(modified, data);
            }

            var patch = Path.Combine(directory, "pages.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var output = Path.Combine(directory, "applied.win");
            var result = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);

            using var applied = Read(output);
            Assert.Equal(3, applied.EmbeddedTextures.Count);
            Assert.False(applied.EmbeddedTextures[0].TextureExternal);
            Assert.Equal((true, 2048, 1024, 3, 5000u), Describe(applied.EmbeddedTextures[1]));
            Assert.Equal((true, 512, 256, 4, 700u), Describe(applied.EmbeddedTextures[2]));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static (bool, int, int, int, uint) Describe(GameMakerEmbeddedTexture page) =>
        (page.TextureExternal, page.TextureWidth, page.TextureHeight, page.IndexInGroup, page.ExternalBlockSize);
}
