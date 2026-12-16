using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT010 for an owned struct copied out of an element: a ref-returning indexer or method (<c>buf[0]</c>,
/// <c>holder.At(1)</c>), a <c>Span</c> or <c>ReadOnlySpan</c> element, or an array element hands out the value in place,
/// and copying it into a variable, or returning it by value, makes a second owner of one value. Reading through the
/// reference (<c>ref var x = ref buf[0]</c>, <c>buf[0].Length</c>, <c>buf[0].Dispose()</c>) and moving the value out
/// with <c>Own.Take(ref buf[0])</c> stay quiet. A class is a reference, so a copy of one is a borrow, not a second owner.
/// </summary>
internal static class ElementCopyRules
{
    public const string CopiedOut =
        "is copied out of its element, so two variables own one value; take a reference to it (ref var x = ref ...), or move it out with Own.Take(ref ...)";

    public static void Analyze(OperationAnalysisContext context, OwnershipModel model)
    {
        var element = context.Operation;
        if (!IsElement(element) || element.Type is not { IsValueType: true } type || !model.IsNonCopyable(type) || !IsCopiedOut(element))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            Descriptors.PAT010_ImplicitCopy,
            element.Syntax.GetLocation(),
            OperationHelpers.Abbreviate(element.Syntax.ToString()),
            CopiedOut));
    }

    /// <summary>A value read in place: an array element, or what a ref-returning indexer or method returns.</summary>
    private static bool IsElement(IOperation operation)
        => operation switch
        {
            IArrayElementReferenceOperation => true,
            IPropertyReferenceOperation { Property: { ReturnsByRef: true } or { ReturnsByRefReadonly: true } } => true,
            IInvocationOperation { TargetMethod: { ReturnsByRef: true } or { ReturnsByRefReadonly: true } } => true,
            _ => false,
        };

    /// <summary>Whether the element's value is copied into a variable or returned by value, rather than used in place.</summary>
    private static bool IsCopiedOut(IOperation element)
    {
        var child = element;
        var parent = element.Parent;
        while (parent is IParenthesizedOperation or IConversionOperation { IsImplicit: true, Conversion.IsIdentity: true })
        {
            child = parent;
            parent = parent.Parent;
        }

        switch (parent)
        {
            case ISimpleAssignmentOperation { IsRef: false } assignment when assignment.Value == child:
                return assignment.Target is not IDiscardOperation;

            case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol.IsRef: false } }:
                return true;

            case IReturnOperation { Kind: OperationKind.Return } @return when @return.ReturnedValue == child:
                return EnclosingFunction(@return) is { ReturnsByRef: false, ReturnsByRefReadonly: false };

            default:
                return false;
        }
    }

    /// <summary>The lambda, local function, or member whose body <paramref name="operation"/> is in.</summary>
    private static IMethodSymbol? EnclosingFunction(IOperation operation)
    {
        for (var current = operation.Parent; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case IAnonymousFunctionOperation lambda:
                    return lambda.Symbol;
                case ILocalFunctionOperation local:
                    return local.Symbol;
            }
        }

        return operation.SemanticModel?.GetEnclosingSymbol(operation.Syntax.SpanStart) as IMethodSymbol;
    }
}
