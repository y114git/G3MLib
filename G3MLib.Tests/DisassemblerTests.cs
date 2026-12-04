using G3MLib.DataFile;
using G3MLib.DataFile.Compiler;
using G3MLib.DataFile.Decompiler;
using G3MLib.DataFile.Models;

namespace G3MLib.Tests;

public sealed class DisassemblerTests
{
    [Fact("DisassemblerTests.cs", 8)]
    public void EmptyCodeReportsMissingLocalsUnlessIgnored()
    {
        GameMakerCode code = new();
        Assert.Equal("; WARNING: Missing code locals, possibly due to unsupported bytecode version or a brand new code entry.\n\n:[end]", code.Disassemble([], null));
        Assert.Equal(":[end]", code.Disassemble([], null, ignoreMissingCodeLocals: true));
        Assert.Empty(Disassembler.FindBlockAddresses(code));
        code.Instructions.Add(new GameMakerInstruction
        {
            Kind = GameMakerInstruction.Opcode.Ret
        });
        Assert.Equal([0u, 1u], Disassembler.FindBlockAddresses(code).Keys);
    }

    [Fact]
    public void LocalVariableIndexFollowsChangesToTheVariableList()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        CodeImportGroup group = new(data);
        group.QueueReplace("gml_Script_probe", "var counter = 1; return counter;");
        group.Import();
        var code = data.Code.ByName("gml_Script_probe");
        var variable = code.FindReferencedLocalVars().First(v => v.Name.Content == "counter");
        var locals = data.CodeLocals.ByName(code.Name.Content);
        string Line() => code.Disassemble(data.Variables, locals).Split('\n').First(l => l.StartsWith(".localvar ", StringComparison.Ordinal) && l.Contains($" {variable.Name.Content} ", StringComparison.Ordinal));

        Assert.EndsWith($" {data.Variables.IndexOf(variable)}", Line(), StringComparison.Ordinal);
        data.Variables.Insert(0, new GameMakerVariable { Name = new GameMakerString("inserted") });
        Assert.EndsWith($" {data.Variables.IndexOf(variable)}", Line(), StringComparison.Ordinal);
    }
}
