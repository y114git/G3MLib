using G3MLib.DataFile.Models;

namespace G3MLib.Tests;

public sealed class InstructionOperandTests
{
    [Fact]
    public void WideOperandsKeepTheReferenceAndAnIntClearsTheHighHalf()
    {
        var variable = new GameMakerVariable();
        var instruction = new GameMakerInstruction { ValueVariable = variable, ValueLong = 0x1_0000_0005 };

        Assert.Same(variable, instruction.ValueVariable);
        Assert.Equal(0x1_0000_0005, instruction.ValueLong);
        Assert.Equal(5, instruction.ValueInt);

        instruction.ValueDouble = -2.5;
        Assert.Equal(-2.5, instruction.ValueDouble);
        Assert.Same(variable, instruction.ValueVariable);

        instruction.ValueInt = -1;
        Assert.Equal(0xFFFF_FFFFL, instruction.ValueLong);
        Assert.Same(variable, instruction.ValueVariable);

        instruction.ValueVariable = null;
        instruction.ValueLong = long.MinValue;
        Assert.Null(instruction.ValueFunction);
        Assert.Equal(long.MinValue, instruction.ValueLong);
    }
}
