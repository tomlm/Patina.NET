using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Patina.Analyzers.Flow;

internal static class OperationHelpers
{
    /// <summary>Strips value-preserving wrappers: parentheses and non-user-defined conversions.</summary>
    public static IOperation? Unwrap(IOperation? operation)
    {
        while (true)
        {
            switch (operation)
            {
                case IParenthesizedOperation parenthesized:
                    operation = parenthesized.Operand;
                    continue;
                case IConversionOperation { Conversion.IsUserDefined: false } conversion:
                    operation = conversion.Operand;
                    continue;
                default:
                    return operation;
            }
        }
    }

    /// <summary>Walks up from <paramref name="operation"/> through value-preserving wrappers.</summary>
    /// <param name="operation">The operation to start from.</param>
    /// <param name="outermost">The outermost wrapper (or the operation itself), i.e. the consumer's direct child.</param>
    /// <returns>The operation that consumes the value, or <see langword="null"/> at a root.</returns>
    public static IOperation? GetConsumer(IOperation operation, out IOperation outermost)
    {
        outermost = operation;
        var parent = operation.Parent;
        while (parent is IParenthesizedOperation or IConversionOperation { Conversion.IsUserDefined: false })
        {
            outermost = parent;
            parent = parent.Parent;
        }

        return parent;
    }

    /// <summary>
    /// In the (non-flow) operation tree, maps the implicit receiver of <c>x?.M()</c> back to <c>x</c>.
    /// Other operations are returned unwrapped.
    /// </summary>
    public static IOperation? ResolveConditionalInstance(IOperation? operation)
    {
        operation = Unwrap(operation);
        if (operation is not IConditionalAccessInstanceOperation instance)
        {
            return operation;
        }

        for (IOperation child = instance, parent = instance.Parent!; parent is not null; child = parent, parent = parent.Parent!)
        {
            if (parent is IConditionalAccessOperation access && access.WhenNotNull == child)
            {
                return Unwrap(access.Operation);
            }
        }

        return operation;
    }

    public static bool IsNullOrDefault(IOperation? operation)
    {
        operation = Unwrap(operation);
        return operation is IDefaultValueOperation
               || (operation is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } });
    }

    /// <summary>
    /// A value that holds nothing: <c>null</c>, <c>default</c> of a reference type, or an empty native handle
    /// (<c>IntPtr.Zero</c>, <c>default(nint)</c>), which is what <c>Marshal.AllocHGlobal</c> and P/Invoke handles are
    /// compared with.
    /// </summary>
    public static bool IsNullConstant(IOperation? operation)
    {
        operation = Unwrap(operation);
        return operation is { ConstantValue: { HasValue: true, Value: null } }
               || operation is IDefaultValueOperation { Type.IsReferenceType: true }
               || operation is IDefaultValueOperation { Type.SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr }
               || operation is IFieldReferenceOperation { Field: { Name: "Zero", IsStatic: true, ContainingType.SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr } };
    }

    /// <summary>Whether <paramref name="operation"/> is (inside) the target of a deconstruction: the <c>a</c> in <c>(a, b) = ...</c>.</summary>
    public static bool IsDeconstructionTarget(IOperation operation)
    {
        var current = operation;
        while (current.Parent is ITupleOperation or IDeclarationExpressionOperation)
        {
            current = current.Parent;
        }

        return current.Parent is IDeconstructionAssignmentOperation deconstruction && deconstruction.Target == current;
    }

    /// <inheritdoc cref="DeconstructionPairs(IOperation, IOperation)"/>
    public static IEnumerable<(IOperation Target, IOperation Value)> DeconstructionPairs(IDeconstructionAssignmentOperation deconstruction)
        => DeconstructionPairs(deconstruction.Target, deconstruction.Value);

    /// <summary>
    /// Each target of a deconstruction with the value it receives, when the value is a tuple written out
    /// (<c>(a, b) = (n, 1)</c>, nested ones too). A <c>Deconstruct</c> call's outputs aren't known.
    /// </summary>
    public static IEnumerable<(IOperation Target, IOperation Value)> DeconstructionPairs(IOperation target, IOperation value)
    {
        if (target is IDeclarationExpressionOperation declaration)
        {
            target = declaration.Expression;
        }

        target = Unwrap(target)!;
        value = Unwrap(value)!;
        if (target is ITupleOperation targets)
        {
            if (value is ITupleOperation values && values.Elements.Length == targets.Elements.Length)
            {
                for (var i = 0; i < targets.Elements.Length; i++)
                {
                    foreach (var pair in DeconstructionPairs(targets.Elements[i], values.Elements[i]))
                    {
                        yield return pair;
                    }
                }
            }

            yield break;
        }

        yield return (target, value);
    }

    /// <summary>Source text for a message: on one line, whitespace collapsed, cut to <paramref name="maxLength"/> characters.</summary>
    public static string Abbreviate(string text, int maxLength = 48)
    {
        text = string.Join(" ", text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= maxLength ? text : text.Substring(0, maxLength - 3) + "...";
    }

    /// <summary>
    /// Whether every path from <paramref name="operation"/> leaves the method by a <c>throw</c>: walking out through the
    /// enclosing statements, a later statement of an enclosing block throws, and nothing that runs before it could return,
    /// break or jump, and no enclosing <c>catch</c> could swallow it. Conservative: false at a loop, switch, lambda or local
    /// function, where falling off a block doesn't reach the next statement.
    /// </summary>
    public static bool AlwaysThrowsAfter(IOperation operation)
    {
        for (var current = operation; current.Parent is { } parent; current = parent)
        {
            switch (parent)
            {
                case IBlockOperation block:
                    var index = block.Operations.IndexOf(current);
                    for (var i = index + 1; index >= 0 && i < block.Operations.Length; i++)
                    {
                        var statement = block.Operations[i];
                        if (statement is IThrowOperation or IExpressionStatementOperation { Operation: IThrowOperation })
                        {
                            return !MayBeCaught(block);
                        }

                        if (MayLeave(statement))
                        {
                            return false;
                        }
                    }

                    break;

                case ILoopOperation or ISwitchOperation or ISwitchCaseOperation
                    or IAnonymousFunctionOperation or ILocalFunctionOperation or IMethodBodyBaseOperation:
                    return false;

                // In a branch of an 'if', the condition ran before and the other branch doesn't run.
                case IConditionalOperation conditional when current == conditional.WhenTrue || current == conditional.WhenFalse:
                    break;

                // After a finally, whatever left the try goes on: a return from its body leaves the method.
                case ITryOperation tryOperation when current == tryOperation.Finally:
                    return false;

                // In a catch, the try body and filter ran before; other catches don't run; a finally can't return.
                case ITryOperation tryOperation when current != tryOperation.Body:
                case ICatchClauseOperation:
                    break;

                // Anywhere else (an 'if' condition, a try body, an expression), the rest of the statement may run after.
                default:
                    foreach (var child in parent.ChildOperations)
                    {
                        if (child != current && MayLeave(child))
                        {
                            return false;
                        }
                    }

                    break;
            }
        }

        return false;

        static bool MayLeave(IOperation statement)
            => statement.DescendantsAndSelf().Any(d => d is IReturnOperation or IBranchOperation
                or IAnonymousFunctionOperation or ILocalFunctionOperation);

        // A throw inside a try body with catch clauses may be caught, and the method go on.
        static bool MayBeCaught(IOperation throwBlock)
        {
            for (IOperation current = throwBlock; current.Parent is { } parent; current = parent)
            {
                if (parent is ITryOperation { Catches.Length: > 0 } tryOperation && current == tryOperation.Body)
                {
                    return true;
                }

                if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
                {
                    return false;
                }
            }

            return false;
        }
    }
}
