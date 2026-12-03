using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.Modding.Integrity;

namespace G3MLib.Tests;

public sealed class DataIntegrityServiceTests
{
    [Fact("DataIntegrityServiceTests.cs", 11)]
    public void ValidateOnlyReportsBrokenFunctionReferenceWithoutMutatingIt()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        var code = GameMakerCode.CreateEmptyEntry(data, "gml_Script_probe");
        GameMakerFunction orphan = new() { Name = data.Strings.MakeString("gml_Script_probe") };
        GameMakerInstruction instruction = new() { ValueFunction = orphan };
        code.Instructions.Add(instruction);
        data.Code.Add(code);

        var result = DataIntegrityService.ValidateOnly(data);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Contains("missing Function", StringComparison.Ordinal));
        Assert.Same(orphan, instruction.ValueFunction);
        Assert.Empty(data.Functions);
    }

    [Fact("DataIntegrityServiceTests.cs", 31)]
    public void RepairAndValidateRestoresFunctionAndSoundReferences()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        var code = GameMakerCode.CreateEmptyEntry(data, "gml_Script_probe");
        GameMakerInstruction instruction = new()
        {
            ValueFunction = new GameMakerFunction { Name = data.Strings.MakeString("gml_Script_probe") }
        };
        code.Instructions.Add(instruction);
        data.Code.Add(code);

        GameMakerEmbeddedAudio audio = new() { Name = data.Strings.MakeString("audio_0000") };
        data.EmbeddedAudio.Add(audio);
        GameMakerSound sound = new()
        {
            Name = data.Strings.MakeString("snd_probe"),
            Type = data.Strings.MakeString(string.Empty),
            GroupID = 0,
            AudioID = 0
        };
        data.Sounds.Add(sound);

        var result = DataIntegrityService.RepairAndValidate(data);

        Assert.True(result.Success);
        Assert.Contains(data.Functions, function => ReferenceEquals(function, instruction.ValueFunction));
        Assert.Same(audio, sound.AudioFile);
        Assert.Null(sound.Type);
        Assert.Contains(result.Repairs, repair => repair.Contains("Function", StringComparison.Ordinal));
        Assert.Contains(result.Repairs, repair => repair.Contains("Sound", StringComparison.Ordinal));
    }

    [Fact("DataIntegrityServiceTests.cs", 66)]
    public void RepairAndValidateRestoresKnown2023Branch()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        data.GeneralInfo.BytecodeVersion = 17;
        data.GeneralInfo.Major = 2023;
        data.GeneralInfo.Minor = 6;
        data.GeneralInfo.Release = 0;
        data.GeneralInfo.Build = 0;
        data.GeneralInfo.Branch = GameMakerGeneralInfo.BranchType.Post2022_0;

        var result = DataIntegrityService.RepairAndValidate(data);

        Assert.Equal(GameMakerGeneralInfo.BranchType.LTS2022_0, data.GeneralInfo.Branch);
        Assert.Contains(result.Repairs, repair => repair.Contains("GeneralInfo branch", StringComparison.Ordinal));
    }

    [Fact]
    public void IssuesCarryCodeChunkAndResourceAndMatchTheTextLists()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        var code = GameMakerCode.CreateEmptyEntry(data, "gml_Script_probe");
        code.Instructions.Add(new GameMakerInstruction { ValueFunction = new GameMakerFunction { Name = data.Strings.MakeString("orphan") } });
        data.Code.Add(code);

        var result = DataIntegrityService.ValidateOnly(data);

        Assert.Equal(result.Errors.Count, result.Issues.Count);
        var issue = result.Issues[0];
        Assert.Equal(new IntegrityIssue(IntegritySeverity.Error, "CODE.MissingFunction", "CODE", "gml_Script_probe", result.Errors[0]), issue);
    }

    [Fact]
    public void RepairsAppearAsIssuesWithoutAResource()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        var code = GameMakerCode.CreateEmptyEntry(data, "gml_Script_probe");
        code.Instructions.Add(new GameMakerInstruction { ValueFunction = new GameMakerFunction { Name = data.Strings.MakeString("gml_Script_probe") } });
        data.Code.Add(code);

        var result = DataIntegrityService.RepairAndValidate(data);

        Assert.All(result.Issues.Where(i => i.Severity == IntegritySeverity.Repair), i => Assert.Null(i.Resource));
        Assert.Equal(result.Repairs.Count, result.Issues.Count(i => i.Severity == IntegritySeverity.Repair));
        Assert.Contains(result.Issues, i => i.Code == "FUNC.RestoredMissing" && i.Chunk == "FUNC");
    }

    [Fact]
    public void ValidateAndRepairHandleAbsentOptionalChunks()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        data.FORM.RemoveChunk("CODE");
        data.FORM.RemoveChunk("SCPT");
        data.FORM.RemoveChunk("SPRT");
        data.FORM.RemoveChunk("TPAG");
        data.FORM.RemoveChunk("SOND");
        data.FORM.RemoveChunk("ROOM");

        Assert.Null(data.Code);
        Assert.Null(data.Rooms);

        var validateResult = DataIntegrityService.ValidateOnly(data);
        var repairResult = DataIntegrityService.RepairAndValidate(data);

        Assert.True(validateResult.Success);
        Assert.True(repairResult.Success);
    }

    [Fact]
    public void ValidateRoomsReportsStaleRoomOrderEntryOnce()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        data.Rooms.Add(new GameMakerRoom { Name = data.Strings.MakeString("room1"), Caption = data.Strings.MakeString("") });
        data.Rooms.Add(new GameMakerRoom { Name = data.Strings.MakeString("room2"), Caption = data.Strings.MakeString("") });
        GameMakerRoom staleRoom = new() { Name = data.Strings.MakeString("room_stale") };
        data.GeneralInfo.RoomOrder.Add(new GameMakerResourceById<GameMakerRoom, GameMakerChunkROOM> { Resource = staleRoom });

        var result = DataIntegrityService.ValidateOnly(data);

        var issue = Assert.Single(result.Issues, i => i.Code == "GEN8.RoomOrderMissingRoom");
        Assert.Equal("GEN8", issue.Chunk);
        Assert.Equal("room_stale", issue.Resource);
    }
}
