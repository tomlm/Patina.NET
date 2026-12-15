using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT024: an owned struct the caller keeps is copied into a borrowing parameter of its own type, and the struct has
/// members that change it. The copy shares the caller's storage: if the callee grows or clears its copy (a
/// <c>PooledList&lt;T&gt;.Add</c> that reallocates), it returns storage the caller still points at. Structs whose
/// only mutating members release them or move them out (<c>RentedArray&lt;T&gt;</c>, <c>TempArray&lt;T&gt;</c>; a
/// borrower's <c>Move()</c> is PAT028) are not reported,
/// and neither are fresh values (nobody keeps the original) or hand-offs to <c>[Owns]</c> parameters.
/// </summary>
internal static class StructCopyRules
{
    public static void AnalyzeArgument(OperationAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
    {
        var argument = (IArgumentOperation)context.Operation;
        if (argument.Parameter is not { RefKind: RefKind.None or RefKind.In } parameter
            || parameter.ContainingSymbol is not IMethodSymbol method
            || argument.Value.Type is not INamedTypeSymbol { IsValueType: true } type
            || !SymbolEqualityComparer.Default.Equals(parameter.Type.OriginalDefinition, type.OriginalDefinition)
            || !model.IsTracked(type, tracking))
        {
            return;
        }

        if (argument.Parent is IInvocationOperation call && OwnershipModel.GetOwnHelper(call.TargetMethod) != OwnHelper.None)
        {
            return;
        }

        var kept = OperationHelpers.Unwrap(argument.Value) switch
        {
            ILocalReferenceOperation local => local.Local.Name,
            IParameterReferenceOperation reference => reference.Parameter.Name,
            IFieldReferenceOperation field => field.Field.Name,
            _ => null,
        };

        if (kept is null
            || model.GetMethodOwnership(method, tracking).GetParameter(parameter.Ordinal).Kind != ParameterOwnershipKind.Borrows
            || !HasMutatingMembers(model, type.OriginalDefinition))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Descriptors.PAT024_OwnedStructCopiedToBorrower, argument.Syntax.GetLocation(), kept, parameter.Name));
    }

    /// <summary>
    /// A public or internal instance method or setter that is not <c>readonly</c> and does not release the struct.
    /// Not cached: it only runs for arguments of tracked struct types, which are rare.
    /// </summary>
    private static bool HasMutatingMembers(OwnershipModel model, INamedTypeSymbol type)
    {
        if (type.IsReadOnly)
        {
            return false;
        }

        foreach (var member in type.GetMembers())
        {
            if (member is IMethodSymbol { IsStatic: false, IsReadOnly: false, MethodKind: MethodKind.Ordinary or MethodKind.PropertySet } candidate
                && candidate.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal
                && candidate.Name is not ("Dispose" or "DisposeAsync")
                && model.GetMethodOwnership(candidate, DisposableTracking.OptIn) is { ReleasesReceiver: false, MovesReceiver: false })
            {
                return true;
            }
        }

        return false;
    }
}
