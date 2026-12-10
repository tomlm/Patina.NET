using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT018: <c>Own.Claim</c> of something Patina knows is owned elsewhere. Claiming the result of an unannotated
/// API is the point of Claim and is allowed; these are the cases where the claim contradicts a declaration.
/// </summary>
internal static class ClaimRules
{
    public static void AnalyzeInvocation(OperationAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (OwnershipModel.GetOwnHelper(invocation.TargetMethod) != OwnHelper.Claim || invocation.Arguments.Length != 1)
        {
            return;
        }

        var claimed = OperationHelpers.Unwrap(invocation.Arguments[0].Value);
        var reason = Contradiction(model, tracking, claimed);
        if (reason is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Descriptors.PAT018_ContradictoryClaim,
                claimed!.Syntax.GetLocation(),
                claimed.Syntax.ToString(),
                reason));
        }
    }

    private static string? Contradiction(OwnershipModel model, DisposableTracking tracking, IOperation? claimed)
    {
        switch (claimed)
        {
            case IAwaitOperation { Operation: var awaited }:
                return Contradiction(model, tracking, OperationHelpers.Unwrap(awaited));

            case IInvocationOperation call when model.GetMethodOwnership(call.TargetMethod, tracking).ReturnDeclaredBorrowed:
                return $"'{call.TargetMethod.Name}' declares that it returns a borrow";

            case IPropertyReferenceOperation property
                when property.Property.GetMethod is { } getter && model.GetMethodOwnership(getter, tracking).ReturnDeclaredBorrowed:
                return $"'{property.Property.Name}' is declared [Borrowed]";

            case IParameterReferenceOperation parameter when IsBorrowedParameter(model, tracking, parameter.Parameter):
                return "it is a borrowed parameter that the caller still owns; mark the parameter [Owns] instead";

            case IFieldReferenceOperation field:
                return OwnershipModel.IsOwnsMember(field.Field)
                    ? $"field '{field.Field.Name}' is owned by its object; use Own.Take(ref {field.Field.Name}) to move it out"
                    : $"field '{field.Field.Name}' belongs to its object, which still owns or shares it";

            default:
                return null;
        }
    }

    private static bool IsBorrowedParameter(OwnershipModel model, DisposableTracking tracking, IParameterSymbol parameter)
    {
        if (OwnershipModel.IsOwnsParameter(parameter) || parameter.ContainingSymbol is not IMethodSymbol method)
        {
            return false;
        }

        return parameter.RefKind is RefKind.None or RefKind.In
               && model.GetMethodOwnership(method, tracking).GetParameter(parameter.Ordinal).Kind == ParameterOwnershipKind.Borrows;
    }
}
