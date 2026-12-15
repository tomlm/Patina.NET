using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Generation;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT046: a <c>[NativeObject]</c> struct allocated from a managed <c>Arena</c> (<c>arena.New&lt;T&gt;()</c>,
/// <c>arena.NewArray&lt;T&gt;(n)</c>, or <c>NativeAllocator.NewObject&lt;T, Arena&gt;</c>). Its handles are pointers, and a
/// managed arena's memory is GC arrays that can move. The generated factories only take native arenas.
/// </summary>
internal static class NativeObjectRules
{
    public static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (!method.IsGenericMethod || method.Name is not ("New" or "NewArray" or "NewObject" or "NewObjectWithGeneration"))
        {
            return;
        }

        var allocated = method.TypeArguments[0];
        if (!NativeObjectModelBuilder.IsNativeObject(allocated))
        {
            return;
        }

        var managed = IsManagedArena(method.ContainingType)
                      || (method.ContainingType is { Name: "NativeAllocator" } && method.TypeArguments.Length == 2 && IsManagedArena(method.TypeArguments[1]));
        if (managed)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Descriptors.PAT046_NativeObjectFromManagedArena,
                invocation.Syntax.GetLocation(),
                allocated.Name,
                method.Name));
        }
    }

    /// <summary>Patina.Runtime's managed <c>Arena</c>.</summary>
    private static bool IsManagedArena(ITypeSymbol? type)
        => type is INamedTypeSymbol { Name: "Arena", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } } };
}
