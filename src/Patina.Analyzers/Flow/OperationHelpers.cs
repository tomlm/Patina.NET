using System;
using System.Collections.Generic;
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

    public static bool IsNullConstant(IOperation? operation)
    {
        operation = Unwrap(operation);
        return operation is { ConstantValue: { HasValue: true, Value: null } } || operation is IDefaultValueOperation { Type.IsReferenceType: true };
    }

    /// <summary>Source text for a message: on one line, whitespace collapsed, cut to <paramref name="maxLength"/> characters.</summary>
    public static string Abbreviate(string text, int maxLength = 48)
    {
        text = string.Join(" ", text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= maxLength ? text : text.Substring(0, maxLength - 3) + "...";
    }
}
