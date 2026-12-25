using G3MLib.DataFile;
using G3MLib.DataFile.Compiler;
using G3MLib.DataFile.Models;

namespace G3MLib.Tests;

public sealed class BuiltinListTests
{
    [Theory]
    [InlineData(2023, 10, false)]
    [InlineData(2023, 11, true)]
    [InlineData(2024, 1, true)]
    public void Includes2023_11FunctionsAtTheCorrectRuntimeVersion(uint major, uint minor, bool expected)
    {
        var data = GameMakerData.CreateNew();
        data.GeneralInfo.Major = major;
        data.GeneralInfo.Minor = minor;

        BuiltinList builtins = new(data);

        Assert.Equal(expected, builtins.Functions.ContainsKey("move_and_collide"));
        Assert.Equal(expected, builtins.Functions.ContainsKey("dbg_view"));
    }

    [Fact]
    public void CleanUpAndTriggerEventsHaveTheirOwnNumbers()
    {
        using var data = GameMakerData.CreateNew2026LTS();

        BuiltinList builtins = new(data);

        Assert.Equal((11.0, 12.0), (builtins.Constants["ev_trigger"], builtins.Constants["ev_cleanup"]));
    }

    [Theory]
    [InlineData("room_name", true)]
    [InlineData("object_name", true)]
    [InlineData("room_get_name", false)]
    public void ANameOfARemovedFunctionIsAVariableUnlessItIsCalled(string name, bool isVariable)
    {
        using var data = GameMakerData.CreateNew2026LTS();
        CodeImportGroup group = new(data);

        group.QueueReplace("gml_Script_probe", $"function probe() {{ return {name}; }}");
        group.QueueReplace("gml_Script_caller", $"function caller() {{ return {name}(0); }}");
        group.Import();

        var instructions = data.Code.Where(code => code?.ParentEntry is null).SelectMany(code => code.Instructions).ToList();
        Assert.Equal(isVariable, instructions.Any(i => i.ValueVariable?.Name.Content == name));
        Assert.Contains(instructions, i => i.Kind == GameMakerInstruction.Opcode.Call && i.ValueFunction?.Name.Content == name);
    }
}
