using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Patina.Generation;

namespace Patina.Analyzers.Rules;

/// <summary>
/// <c>[ArenaObject]</c> on a class implies <c>[Recyclable]</c>. PAT049: such a class used with <c>ObjectPool&lt;T&gt;</c>,
/// whose objects aren't arena-bound. PAT050: <c>[Recyclable]</c> written beside it anyway.
/// </summary>
internal static class ArenaObjectRules
{
    /// <summary>PAT049: <c>ObjectPool&lt;Node&gt;</c> anywhere (a field, <c>new</c>, <c>.Shared</c>) for an <c>[ArenaObject]</c> class.</summary>
    public static void AnalyzeGenericName(SyntaxNodeAnalysisContext context)
    {
        var name = (GenericNameSyntax)context.Node;
        if (name.Identifier.ValueText != "ObjectPool" || name.TypeArgumentList.Arguments.Count != 1
            || context.SemanticModel.GetSymbolInfo(name, context.CancellationToken).Symbol is not INamedTypeSymbol type
            || !IsRuntimeObjectPool(type)
            || type.TypeArguments[0] is not INamedTypeSymbol element
            || !RecyclableModelBuilder.IsArenaObjectClass(element))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Descriptors.PAT049_ArenaObjectInObjectPool, name.GetLocation(), element.Name));
    }

    /// <summary>PAT050: <c>[ArenaObject, Recyclable]</c> on a class; reported on <c>[Recyclable]</c>.</summary>
    public static void AnalyzeType(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (!RecyclableModelBuilder.IsArenaObjectClass(type)
            || RecyclableModelBuilder.FindRecyclableAttribute(type) is not { ApplicationSyntaxReference: { } reference })
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            Descriptors.PAT050_RedundantRecyclable,
            Location.Create(reference.SyntaxTree, reference.Span),
            type.Name));
    }

    private static bool IsRuntimeObjectPool(INamedTypeSymbol type)
        => type.OriginalDefinition is { Name: "ObjectPool", Arity: 1, ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } } };
}
