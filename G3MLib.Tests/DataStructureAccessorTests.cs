using G3MLib.Analyzer.Mock;
using G3MLib.Analyzer.Decompiler;

namespace G3MLib.Tests;

public class DataStructureAccessorTests
{
    [Fact]
    public void NonArrayAccessorsCompileAndRoundTrip()
    {
        GameContextMock gameContext = new();
        TestUtil.VerifyRoundTrip("""
            list[| 0] = 1;
            value = list[| 0];
            map[? "key"] = 2;
            value2 = map[? "key"];
            grid[# 0, 1] = 3;
            value3 = grid[# 0, 1];
            data_struct[$ "key"] = 4;
            value4 = data_struct[$ "key"];
            """, gameContext: gameContext);
    }

    [Fact]
    public void AccessorCleanupCanBeDisabled()
    {
        TestUtil.VerifyRoundTrip("""
            ds_list_set(list, 0, 1);
            value = ds_list_find_value(list, 0);
            variable_struct_set(data_struct, "key", 2);
            value2 = variable_struct_get(data_struct, "key");
            """, decompileSettings: new DecompileSettings
        {
            CleanupDataStructureAccessors = false,
            CleanupStructVariableAccessors = false
        });
    }

    [Theory]
    [InlineData("list[| i] += 2;", "list[| i] = list[| i] + 2;")]
    [InlineData("map[? \"key\"] -= 1 + b;", "map[? \"key\"] = map[? \"key\"] - (1 + b);")]
    [InlineData("grid[# x, y]++;", "grid[# x, y] = grid[# x, y] + 1;")]
    [InlineData("--data_struct[$ \"key\"];", "data_struct[$ \"key\"] = data_struct[$ \"key\"] - 1;")]
    [InlineData("map[? string(i)] |= 4;", "map[? string(i)] = map[? string(i)] | 4;")]
    [InlineData("map[? \"key\"] ??= 5;", "map[? \"key\"] = map[? \"key\"] ?? 5;")]
    public void CompoundNonArrayAccessorAssignmentReadsAndStores(string compound, string plain)
    {
        Assert.Equal(
            TestUtil.CompileCode(plain).Item1.Instructions.Select(i => i.ToString()),
            TestUtil.CompileCode(compound).Item1.Instructions.Select(i => i.ToString()));
    }

    [Theory]
    [InlineData("list[| irandom(3)] += 1;")]
    [InlineData("map[? next_key()]++;")]
    [InlineData("list[| i++] *= 3;")]
    [InlineData("lists[i++][| 0] += 1;")]
    [InlineData("value = list[| 0]++;")]
    public void CompoundNonArrayAccessorAssignmentWithSideEffectsReportsAnError(string code)
    {
        Assert.Throws<TestCompileErrorException>(() => TestUtil.CompileCode(code));
    }
}
