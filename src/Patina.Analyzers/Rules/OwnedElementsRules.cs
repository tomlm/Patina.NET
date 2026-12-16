using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT056: <c>RentedArray&lt;T&gt;.Memory</c> or <c>.Segment</c> where <c>T</c> is disposable. The array owns its
/// elements then and lends them only as a span, so both throw <c>NotSupportedException</c> every time: a
/// <c>Memory&lt;T&gt;</c> or an array kept past <c>Dispose</c> would let the elements be copied where nothing follows them.
/// The condition is the run-time one, <c>typeof(IDisposable).IsAssignableFrom(typeof(T))</c>.
/// </summary>
internal static class OwnedElementsRules
{
    public static void AnalyzeProperty(OperationAnalysisContext context)
    {
        var reference = (IPropertyReferenceOperation)context.Operation;
        if (reference.Property is not { Name: "Memory" or "Segment", ContainingType: { } array }
            || !IsRentedArray(array)
            || array.TypeArguments[0] is not { } element
            || !IsDisposable(element))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            Descriptors.PAT056_MemoryOfOwnedElements,
            reference.Syntax.GetLocation(),
            reference.Property.Name,
            element.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static bool IsRentedArray(INamedTypeSymbol type)
        => type is { Name: "RentedArray", Arity: 1, ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } } };

    private static bool IsDisposable(ITypeSymbol type)
        => type.SpecialType == SpecialType.System_IDisposable
           || type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable);
}
