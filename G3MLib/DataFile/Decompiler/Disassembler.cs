using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using G3MLib.DataFile.Models;

namespace G3MLib.DataFile.Decompiler;

/// <summary>
/// Where an instruction was printed by the disassembler.
/// </summary>
/// <param name="InstructionOffset">Byte offset of the instruction in the code entry.</param>
/// <param name="TextOffset">Offset of the line in the disassembly text.</param>
/// <param name="Line">One-based line number.</param>
public readonly record struct DisassemblyLine(int InstructionOffset, int TextOffset, int Line);

public static class Disassembler
{
    // Position of each variable per list version. IndexOf over all variables for every local made disassembling
    // every entry of a large data file quadratic.
    private sealed record VariablePositions(int Version, Dictionary<GameMakerVariable, int> Positions);

    private static readonly ConditionalWeakTable<IList<GameMakerVariable>, VariablePositions> VariablePositionCache = new();

    private static int IndexOfVariable(IList<GameMakerVariable> vars, GameMakerVariable variable)
    {
        if (vars is not IVersionedList versioned)
        {
            return vars.IndexOf(variable);
        }
        var version = versioned.Version;
        if (!VariablePositionCache.TryGetValue(vars, out var cached) || cached.Version != version)
        {
            Dictionary<GameMakerVariable, int> positions = new(vars.Count, ReferenceEqualityComparer.Instance);
            for (var i = 0; i < vars.Count; i++)
            {
                if (vars[i] is { } item)
                {
                    positions.TryAdd(item, i);
                }
            }
            // A list changed while it was read is not cached
            if (versioned.Version != version)
            {
                return vars.IndexOf(variable);
            }
            cached = new VariablePositions(version, positions);
            VariablePositionCache.AddOrUpdate(vars, cached);
        }
        return cached.Positions.TryGetValue(variable, out var position) ? position : -1;
    }

    private static void AppendLocalVarDefinitionsToStringBuilder(StringBuilder sb, GameMakerCode code, IList<GameMakerVariable> vars, GameMakerCodeLocals locals)
    {
        if (locals is null)
        {
            sb.Append("; Missing code locals, possibly due to unsupported bytecode version or brand new code entry.\n");
            return;
        }

        var referenced = code.FindReferencedLocalVars();
        if (locals.Name != code.Name)
            throw new GameMakerSerializationException("Name of the locals block does not match name of the code block!");
        foreach (var arg in locals.Locals)
        {
            sb.Append(".localvar ");
            sb.Append(arg.Index);
            sb.Append(' ');
            sb.Append(arg.Name.Content);
            var refVar = referenced.FirstOrDefault(x => x.Name == arg.Name && x.VarID == arg.Index);
            if (refVar is not null)
            {
                sb.Append(' ');
                sb.Append(IndexOfVariable(vars, refVar));
            }
            sb.Append('\n');
        }
    }

    public static string Disassemble(this GameMakerCode code, IList<GameMakerVariable> vars, GameMakerCodeLocals? locals, bool ignoreMissingCodeLocals = false)
    {
        ArgumentNullException.ThrowIfNull(code);
        return Disassemble(code, vars, locals, ignoreMissingCodeLocals, null);
    }

    /// <summary>
    /// Disassembles the code entry and also returns where each instruction was printed, to jump between
    /// disassembly lines and decompiler source map entries by instruction offset.
    /// </summary>
    public static string Disassemble(this GameMakerCode code, IList<GameMakerVariable> vars, GameMakerCodeLocals? locals, bool ignoreMissingCodeLocals, out IReadOnlyList<DisassemblyLine> lines)
    {
        ArgumentNullException.ThrowIfNull(code);
        List<DisassemblyLine> collected = new(code.Instructions.Count);
        var text = Disassemble(code, vars, locals, ignoreMissingCodeLocals, collected);
        Analyzer.Compiler.LineMap map = new(text);
        foreach (ref var line in collected.Items())
        {
            line = line with { Line = map.GetPosition(line.TextOffset).Line };
        }
        lines = collected;
        return text;
    }

    private static string Disassemble(GameMakerCode code, IList<GameMakerVariable> vars, GameMakerCodeLocals? locals, bool ignoreMissingCodeLocals, List<DisassemblyLine>? lines)
    {
        // This StringBuilder is shared with the ToString method of the code instructions.
        // Experimentation has shown that 200 is a good enough starting value for it (now changed to 256).
        // 300 seemed too high and 100 too low. This may change in the future.
        StringBuilder sb = new(256);

        var printedLocalVars = true;
        if (locals is null && !code.WeirdLocalFlag)
        {
            if (ignoreMissingCodeLocals)
            {
                printedLocalVars = false;
            }
            else
            {
                sb.Append("; WARNING: Missing code locals, possibly due to unsupported bytecode version or a brand new code entry.\n");
            }
        }
        else if (locals is null && code.WeirdLocalFlag)
        {
            printedLocalVars = false;
        }
        else
        {
            AppendLocalVarDefinitionsToStringBuilder(sb, code, vars, locals);
        }

        // Collect fragments (sub-functions/child code entries)
        Dictionary<uint, string> fragments = new(code.ChildEntries.Count);
        foreach (var dup in code.ChildEntries)
        {
            fragments.Add(dup.Offset / 4, $"{dup.Name?.Content ?? "<null>"} (locals={dup.LocalsCount}, argc={dup.ArgumentsCount})");
        }

        // Find addresses of all blocks
        var blocks = FindBlockAddresses(code);

        uint address = 0;
        foreach (var inst in code.Instructions)
        {
            // Print an extra newline for fragments/blocks if local vars were printed at the beginning,
            // or if any instructions have already been printed.
            var doNewline = printedLocalVars || address > 0;

            if (fragments.TryGetValue(address, out var entry))
            {
                sb.Append('\n');
                sb.Append(CultureInfo.InvariantCulture, $"> {entry}\n");

                // No need for a second newline before blocks
                doNewline = false;
            }

            if (blocks.TryGetValue(address, out var ind))
            {
                if (doNewline)
                {
                    sb.Append('\n');
                }
                sb.Append(CultureInfo.InvariantCulture, $":[{ind}]\n");
            }

            lines?.Add(new DisassemblyLine((int)address * 4, sb.Length, 0));
            inst.ToString(sb, code, address, blocks);
            sb.Append('\n');

            // Advance address to next instruction
            address += inst.CalculateInstructionSize();
        }

        if (printedLocalVars || address > 0)
        {
            sb.Append('\n');
        }
        sb.Append(":[end]");

        return sb.ToString();
    }

    public static Dictionary<uint, uint> FindBlockAddresses(GameMakerCode code)
    {
        ArgumentNullException.ThrowIfNull(code);
        // Use a sorted set, so that block indices can be calculated
        SortedSet<uint> addresses = [];

        // Add initial block, if any instructions exist
        if (code.Instructions.Count > 0)
        {
            addresses.Add(0);
        }

        // Add all other blocks based
        uint currentAddress = 0;
        foreach (var inst in code.Instructions)
        {
            switch (inst.Kind)
            {
                case GameMakerInstruction.Opcode.B:
                case GameMakerInstruction.Opcode.Bf:
                case GameMakerInstruction.Opcode.Bt:
                case GameMakerInstruction.Opcode.PushEnv:
                    addresses.Add(currentAddress + 1);
                    addresses.Add((uint)(currentAddress + inst.JumpOffset));
                    break;
                case GameMakerInstruction.Opcode.PopEnv:
                    if (!inst.JumpOffsetPopenvExitMagic)
                    {
                        addresses.Add((uint)(currentAddress + inst.JumpOffset));
                    }
                    break;
                case GameMakerInstruction.Opcode.Exit:
                case GameMakerInstruction.Opcode.Ret:
                    addresses.Add(currentAddress + 1);
                    break;
            }
            currentAddress += inst.CalculateInstructionSize();
        }

        // Convert to an index lookup
        Dictionary<uint, uint> blockIndicesByAddress = new(addresses.Count);
        uint blockIndex = 0;
        foreach (var address in addresses)
        {
            blockIndicesByAddress.Add(address, blockIndex);
            blockIndex++;
        }
        return blockIndicesByAddress;
    }
}
