using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.DataFile.Util;
using G3MLib.Modding.Patching;
using G3MLib.Modding.Resources;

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

    // Patches made before external pages were carried hold a 1 by 1 placeholder for them.
    [Fact]
    public async Task AnOldPatchKeepsAnExternalPageOfTheTarget()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-exttex-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureExternal = true, TextureData = null!, TextureWidth = 64, TextureHeight = 32, IndexInGroup = 2, ExternalBlockSize = 900 });
                data.TexturePageItems.Add(new GameMakerTexturePageItem { TexturePage = data.EmbeddedTextures[0], SourceWidth = 4, SourceHeight = 4, TargetWidth = 4, TargetHeight = 4, BoundingWidth = 4, BoundingHeight = 4 });
                Write(original, data);
            }
            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                data.EmbeddedTextures[0].TextureWidth = 128;
                Write(modified, data);
            }
            var patch = Path.Combine(directory, "pages.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            using (var zip = System.IO.Compression.ZipFile.Open(patch, System.IO.Compression.ZipArchiveMode.Update))
            {
                var entry = zip.GetEntry("EmbeddedTextures/texture_0000/texture_0000.json")!;
                entry.Delete();
                using var writer = new StreamWriter(zip.CreateEntry("EmbeddedTextures/texture_0000/texture_0000.json").Open());
                writer.Write("{\"index\": 0, \"name\": \"Texture 0\", \"scaled\": 1, \"generatedMips\": 0, \"format\": \"RawBgra\"}");
                using var bin = zip.CreateEntry("EmbeddedTextures/texture_0000/texture_0000.bin").Open();
                bin.Write([0, 0, 0, 0]);
            }
            var output = Path.Combine(directory, "applied.win");
            var result = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);
            using var applied = Read(output);
            Assert.Equal((true, 64, 32, 2, 900u), Describe(applied.EmbeddedTextures[0]));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AnExternalPageWhosePictureCannotBeConvertedKeepsItsMetadata()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-exttex-").FullName;
        try
        {
            using var data = GameMakerData.CreateNew2026LTS();
            var broken = new byte[32];
            broken[12] = 4;
            broken[16] = 4;
            data.EmbeddedTextures.Add(new GameMakerEmbeddedTexture { Name = data.Strings.MakeString("Texture 0"), TextureExternal = true, TextureData = new GameMakerEmbeddedTexture.TexData { Image = GMImage.FromDds(broken) }, TextureWidth = 64, TextureHeight = 32, IndexInGroup = 2, ExternalBlockSize = 900 });
            ResourceExportService.ExportEmbeddedTextures(data, directory);
            Assert.True(File.Exists(Path.Combine(directory, "EmbeddedTextures", "texture_0000", "texture_0000.json")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static (bool, int, int, int, uint) Describe(GameMakerEmbeddedTexture page) =>
        (page.TextureExternal, page.TextureWidth, page.TextureHeight, page.IndexInGroup, page.ExternalBlockSize);
}
