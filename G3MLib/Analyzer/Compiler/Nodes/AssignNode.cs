/*
  This Source Code Form is subject to the terms of the Mozilla Public
  License, v. 2.0. If a copy of the MPL was not distributed with this
  file, You can obtain one at https://mozilla.org/MPL/2.0/.
*/

using G3MLib.Analyzer.Compiler.Bytecode;
using G3MLib.Analyzer.Compiler.Lexer;
using G3MLib.Analyzer.Compiler.Parser;
using static G3MLib.Analyzer.IGMInstruction;

namespace G3MLib.Analyzer.Compiler.Nodes;

/// <summary>
/// Represents an assignment statement in the AST.
/// </summary>
internal sealed class AssignNode : IASTNode
{
    /// <summary>
    /// Expression being assigned to.
    /// </summary>
    public IAssignableASTNode Destination { get; private set; }

    /// <summary>
    /// The expression being evaluted and assigned to the destination.
    /// </summary>
    public IASTNode Expression { get; private set; }

    /// <summary>
    /// Kind of assignment being performed.
    /// </summary>
    public AssignKind Kind { get; }

    /// <inheritdoc/>
    public IToken? NearbyToken => Destination.NearbyToken;

    public enum AssignKind
    {
        Normal,
        CompoundPlus,
        CompoundMinus,
        CompoundTimes,
        CompoundDivide,
        CompoundMod,
        CompoundBitwiseAnd,
        CompoundBitwiseOr,
        CompoundBitwiseXor
    }

    /// <summary>
    /// Creates an assignment node from the given destination and expression.
    /// </summary>
    public AssignNode(AssignKind kind, IAssignableASTNode destination, IASTNode expression)
    {
        Kind = kind;
        Destination = destination;
        Expression = expression;
    }

    /// <inheritdoc/>
    public IASTNode PostProcess(ParseContext context)
    {
        if (Kind != AssignKind.Normal && Destination is AccessorNode { IsNonArrayAccessor: true } accessor)
        {
            return accessor.LowerCompoundAssignment(context, current => new BinaryChainNode(NearbyToken, [current, Expression], [Kind switch
            {
                AssignKind.CompoundPlus => BinaryChainNode.BinaryOperation.Add,
                AssignKind.CompoundMinus => BinaryChainNode.BinaryOperation.Subtract,
                AssignKind.CompoundTimes => BinaryChainNode.BinaryOperation.Multiply,
                AssignKind.CompoundDivide => BinaryChainNode.BinaryOperation.Divide,
                AssignKind.CompoundMod => BinaryChainNode.BinaryOperation.GMLModulo,
                AssignKind.CompoundBitwiseAnd => BinaryChainNode.BinaryOperation.BitwiseAnd,
                AssignKind.CompoundBitwiseOr => BinaryChainNode.BinaryOperation.BitwiseOr,
                AssignKind.CompoundBitwiseXor => BinaryChainNode.BinaryOperation.BitwiseXor,
                _ => throw new InvalidOperationException("Unknown compound assignment")
            }]));
        }

        Destination = Destination.PostProcess(context) as IAssignableASTNode ?? throw new InvalidOperationException("Destination no longer assignable");
        Expression = Expression.PostProcess(context);

        // Remove variable assignments to themselves
        if (Kind == AssignKind.Normal &&
            Destination is SimpleVariableNode { VariableName: string destName, CollapsedFromDot: false } &&
            Expression is SimpleVariableNode { VariableName: string exprName, CollapsedFromDot: false } &&
            destName == exprName &&
            !context.CompileContext.GameContext.Bytecode14OrLower)
        {
            return EmptyNode.Create();
        }

        return this;
    }

    /// <inheritdoc/>
    public IASTNode Duplicate(ParseContext context)
    {
        return new AssignNode(
            Kind,
            Destination.Duplicate(context) as IAssignableASTNode ?? throw new InvalidOperationException("Destination no longer assignable"),
            Expression.Duplicate(context)
        );
    }

    /// <inheritdoc/>
    public void GenerateCode(BytecodeContext context)
    {
        if (Kind == AssignKind.Normal && Destination is AccessorNode accessor && accessor.TryGenerateNonArrayAssignment(context, Expression))
        {
            return;
        }

        if (Destination is AccessorNode { Kind: not AccessorNode.AccessorKind.Array and not AccessorNode.AccessorKind.ArrayDirect })
        {
            context.CompileContext.PushError("Compound non-array accessor assignments are not supported", NearbyToken);
            return;
        }

        // Handle array copy-on-write
        var canGenerateArrayOwners = context.CanGenerateArrayOwners;
        if (canGenerateArrayOwners &&
            (ArrayOwners.ContainsArrayAccessor(Destination) || ArrayOwners.ContainsNewArrayLiteral(Expression) ||
             ArrayOwners.IsArraySetFunctionOrContainsSubLiteral(Destination)))
        {
            context.CanGenerateArrayOwners = false;
            ArrayOwners.GenerateSetArrayOwner(context, Destination);
        }

        // Generate actual assignment
        switch (Kind)
        {
            case AssignKind.Normal:
                Expression.GenerateCode(context);
                Destination.GenerateAssignCode(context);
                break;
            case AssignKind.CompoundPlus:
                Destination.GenerateCompoundAssignCode(context, Expression, Opcode.Add);
                break;
            case AssignKind.CompoundMinus:
                Destination.GenerateCompoundAssignCode(context, Expression, Opcode.Subtract);
                break;
            case AssignKind.CompoundTimes:
                Destination.GenerateCompoundAssignCode(context, Expression, Opcode.Multiply);
                break;
            case AssignKind.CompoundDivide:
                Destination.GenerateCompoundAssignCode(context, Expression, Opcode.Divide);
                break;
            case AssignKind.CompoundMod:
                Destination.GenerateCompoundAssignCode(context, Expression, Opcode.GMLModulo);
                break;
            case AssignKind.CompoundBitwiseAnd:
                Destination.GenerateCompoundAssignCode(context, Expression, Opcode.And);
                break;
            case AssignKind.CompoundBitwiseOr:
                Destination.GenerateCompoundAssignCode(context, Expression, Opcode.Or);
                break;
            case AssignKind.CompoundBitwiseXor:
                Destination.GenerateCompoundAssignCode(context, Expression, Opcode.Xor);
                break;
        }

        // Restore array owner state
        context.CanGenerateArrayOwners = canGenerateArrayOwners;
    }

    /// <summary>
    /// Performs the inner operation for a compound assignment, given its opcode.
    /// </summary>
    public static void PerformCompoundOperation(BytecodeContext context, Opcode operationOpcode)
    {
        // Pull expression type from stack
        var operationDataType = context.PeekDataType();
        if (operationOpcode is Opcode.And or Opcode.Or or Opcode.Xor)
        {
            // Bitwise operations convert to 64-bit integers (32-bit integers in older versions)
            if (context.CompileContext.GameContext.UsingLongCompoundBitwise)
            {
                context.ConvertDataType(DataType.Int64);
                operationDataType = DataType.Int64;
            }
            else
            {
                if (operationDataType == DataType.Int64)
                {
                    // Don't want operation type on stack anymore, so just remove it
                    context.PopDataType();
                }
                else
                {
                    context.ConvertDataType(DataType.Int32);
                    operationDataType = DataType.Int32;
                }
            }
        }
        else if (operationDataType == DataType.Boolean)
        {
            // Booleans convert to integers
            context.Emit(Opcode.Convert, DataType.Boolean, DataType.Int32);
            context.PopDataType();
            operationDataType = DataType.Int32;
        }
        else
        {
            // Don't want operation type on stack anymore, so just remove it
            context.PopDataType();
        }

        // Perform the operation
        context.Emit(operationOpcode, operationDataType, DataType.Variable);
    }

    /// <inheritdoc/>
    public IEnumerable<IASTNode> EnumerateChildren()
    {
        yield return Destination;
        yield return Expression;
    }
}
