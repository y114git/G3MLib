using G3MLib.DataFile;
using G3MLib.DataFile.Models;

namespace G3MLib.Tests;

public class BranchDetectionTests
{
    [Fact]
    public void NewDataHasNoDetectionEvidence()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        Assert.False(data.IsLTSBranch());
        Assert.Null(data.GeneralInfo.BranchSource);
    }

    [Fact]
    public void ReadingNamesTheChunkThatDecidedTheBranch()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        using var stream = new MemoryStream();
        GameMakerIO.Write(stream, data);
        stream.Position = 0;
        using var read = GameMakerIO.Read(stream);
        // The UILR chunk exempts the file from LTS, a later chunk then raised the version
        Assert.False(read.IsLTSBranch());
        Assert.Equal("UILR", read.GeneralInfo.BranchSource);
        Assert.Equal("FONT", read.GeneralInfo.VersionSource);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void ANewFileOfAnOlderVersionIsReadAndWrittenInTheLayoutOfItsRunner(bool font, bool text, bool group)
    {
        using var data = GameMakerData.CreateNew2026LTS();
        data.SetLTS(true);
        data.GeneralInfo.BytecodeVersion = 16;
        if (font)
            data.Fonts.Add(new GameMakerFont { Name = data.Strings.MakeString("fnt_old"), LineHeight = 23, Glyphs = [new() { Character = 32, Shift = 9 }] });
        if (text)
        {
            data.Rooms[0].Layers.Add(new GameMakerRoom.Layer
            {
                ParentRoom = data.Rooms[0],
                LayerName = data.Strings.MakeString("Texts"),
                LayerType = GameMakerRoom.LayerType.Assets,
                Data = new GameMakerRoom.Layer.LayerAssetsData { TextItems = [new() { Name = data.Strings.MakeString("text_old"), Text = data.Strings.MakeString("Hello") }] }
            });
        }
        if (group)
            data.TextureGroupInfo.Add(new GameMakerTextureGroupInfo { Name = data.Strings.MakeString("Default"), Directory = data.Strings.MakeString(""), Extension = data.Strings.MakeString("") });

        using var opened = Reread(data);
        using var saved = Reread(opened);

        foreach (var read in new[] { opened, saved })
        {
            Assert.False(read.IsLTSBranch());
            Assert.Equal(17, read.GeneralInfo.BytecodeVersion);
            if (font)
                Assert.Equal(23u, Assert.Single(read.Fonts).LineHeight);
            if (text)
                Assert.Equal("Hello", Assert.Single(Assert.Single(read.Rooms[0].Layers).AssetsData.TextItems).Text.Content);
            if (group)
                Assert.Equal("Default", Assert.Single(read.TextureGroupInfo).Name.Content);
        }
    }

    private static GameMakerData Reread(GameMakerData data)
    {
        using MemoryStream stream = new();
        GameMakerIO.Write(stream, data);
        stream.Position = 0;
        return GameMakerIO.Read(stream, (warning, _) => Assert.Fail(warning));
    }
}
