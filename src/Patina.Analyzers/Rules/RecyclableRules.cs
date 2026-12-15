using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Generation;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT039: <c>NewObject</c> called on an allocator for a <c>[Recyclable]</c> class, which skips its constructor.
/// PAT040: a <c>[Recyclable]</c> class's generated <c>arena.New&lt;T&gt;(...)</c> called for a subclass it doesn't build.
/// </summary>
internal static class RecyclableRules
{
    /// <summary>
    /// On PAT039: <c>"arena"</c> or <c>"pool"</c> when the call can become <c>arena.New&lt;T&gt;()</c> or <c>pool.New()</c> (a
    /// concrete <c>Arena</c> or <c>InstancePool&lt;T&gt;</c>, and a constructor that takes no arguments); absent otherwise.
    /// </summary>
    public const string FixProperty = "Patina.RecyclableFix";

    public static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        switch (invocation.TargetMethod.Name)
        {
            case "NewObject":
                AnalyzeNewObject(context, invocation);
                break;

            case "New":
                AnalyzeFactory(context, invocation);
                break;
        }
    }

    private static void AnalyzeNewObject(OperationAnalysisContext context, IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        if (method.IsStatic || method.Parameters.Length != 0
            || invocation.Type is not INamedTypeSymbol type || !RecyclableModelBuilder.IsRecyclable(type)
            || AllocatorKind(method.ContainingType) is not { } kind)
        {
            return;
        }

        var receiver = invocation.Syntax is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access }
            ? access.Expression.ToString()
            : kind;
        var receiverType = invocation.Instance?.Type as INamedTypeSymbol;
        var concrete = receiverType is not null && IsPatinaRuntimeType(receiverType.OriginalDefinition, kind == "arena" ? "Arena" : "InstancePool");
        var suggestion = !concrete
            ? $"{type.Name}Recycling.Construct({(kind == "arena" ? "ref " : "in ")}{receiver}, ...)"
            : kind == "arena"
                ? $"{receiver}.New<{type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}>(...)"
                : $"{receiver}.New(...)";

        // The fix rewrites NewObject to New, so the call takes no arguments: only for a constructor that takes none, and
        // for the arena form only for a non-generic class (New<Cell<int>, int>() needs the class's type arguments too).
        var properties = ImmutableDictionary<string, string?>.Empty;
        if (concrete && (kind == "pool" || !type.IsGenericType)
            && RecyclableModelBuilder.FactoryConstructors(type.OriginalDefinition).Any(c => c.Parameters.All(p => (p.IsOptional || p.IsParams) && p.RefKind == RefKind.None)))
        {
            properties = properties.Add(FixProperty, kind);
        }

        context.ReportDiagnostic(Diagnostic.Create(
            Descriptors.PAT039_NewObjectSkipsConstructor,
            invocation.Syntax.GetLocation(),
            properties,
            $"{receiver}.{method.Name}{(method.IsGenericMethod ? "<" + type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) + ">" : "")}()",
            type.Name,
            suggestion));
    }

    /// <summary>The generated <c>New&lt;TSelf&gt;(this in Arena arena, ...)</c> of class X, called with a <c>TSelf</c> that isn't X.</summary>
    private static void AnalyzeFactory(OperationAnalysisContext context, IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        if (!method.IsExtensionMethod || !method.IsGenericMethod
            || !method.ContainingType.Name.EndsWith("RecyclingExtensions", System.StringComparison.Ordinal)
            || !DisposeModelBuilder.IsPatinaGenerated(method.ContainingType))
        {
            return;
        }

        // The class the factory builds: the IRecyclable<X> constraint on TSelf that names a [Recyclable] class.
        var built = method.OriginalDefinition.TypeParameters[0].ConstraintTypes
            .OfType<INamedTypeSymbol>()
            .Select(c => c.TypeArguments.FirstOrDefault())
            .FirstOrDefault(t => RecyclableModelBuilder.IsRecyclable(t));
        if (built is null || method.TypeArguments[0] is not INamedTypeSymbol requested
            || SymbolEqualityComparer.Default.Equals(requested.OriginalDefinition, built.OriginalDefinition))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Descriptors.PAT040_RecyclableFactoryTypeMismatch, invocation.Syntax.GetLocation(), requested.Name, built.Name));
    }

    /// <summary>"arena" for <c>IArena</c> and its implementations, "pool" for <c>IInstancePool&lt;T&gt;</c> and its; otherwise null.</summary>
    private static string? AllocatorKind(INamedTypeSymbol type)
    {
        if (IsPatinaRuntimeType(type.OriginalDefinition, "IArena") || type.AllInterfaces.Any(i => IsPatinaRuntimeType(i, "IArena")))
        {
            return "arena";
        }

        if (IsPatinaRuntimeType(type.OriginalDefinition, "IInstancePool") || type.AllInterfaces.Any(i => IsPatinaRuntimeType(i.OriginalDefinition, "IInstancePool")))
        {
            return "pool";
        }

        return null;
    }

    private static bool IsPatinaRuntimeType(INamedTypeSymbol type, string name)
        => type.Name == name
           && type.ContainingNamespace is { Name: "Runtime", ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } };
}
