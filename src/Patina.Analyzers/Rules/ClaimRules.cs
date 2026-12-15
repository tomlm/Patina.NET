using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// The ownership assertions Patina takes on trust. PAT018: <c>Own.Claim</c> of something Patina knows is owned
/// elsewhere (a contradiction). PAT019: every other <c>Own.Claim</c>, and every <c>Own.Give</c> into a parameter
/// that does not declare ownership (an inventory, Info by default, like auditing 'unsafe' in Rust). PAT048: an
/// <c>Own.Give</c> that clears a <c>readonly</c> field.
/// </summary>
internal static class ClaimRules
{
    public static void AnalyzeInvocation(OperationAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (invocation.Arguments.Length != 1)
        {
            return;
        }

        switch (OwnershipModel.GetOwnHelper(invocation.TargetMethod))
        {
            case OwnHelper.Claim:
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
                else if (!IsAlreadyOwned(claimed))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        Descriptors.PAT019_UnverifiedAssertion,
                        invocation.Syntax.GetLocation(),
                        $"Own.Claim takes ownership from {Describe(claimed)}, which does not declare that it hands ownership over"));
                }

                break;

            case OwnHelper.Give:
                // Own.Give(_readonlyField) clears the field through its 'in' reference: legal, but a surprise.
                if (OperationHelpers.Unwrap(invocation.Arguments[0].Value) is IFieldReferenceOperation { Field.IsReadOnly: true } readonlyField)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        Descriptors.PAT048_GiveClearsReadonlyField,
                        readonlyField.Syntax.GetLocation(),
                        readonlyField.Field.Name));
                }

                // Own.Give as an argument to a parameter that only borrows: a hand-off Patina cannot check.
                if (OperationHelpers.GetConsumer(invocation, out _) is IArgumentOperation { Parameter: { ContainingSymbol: IMethodSymbol method } parameter } argument
                    && OwnershipModel.GetOwnHelper(method) == OwnHelper.None
                    && parameter.RefKind is RefKind.None or RefKind.In
                    && model.GetMethodOwnership(method, tracking).GetParameter(parameter.Ordinal).Kind == ParameterOwnershipKind.Borrows)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        Descriptors.PAT019_UnverifiedAssertion,
                        invocation.Syntax.GetLocation(),
                        $"Own.Give hands ownership to '{method.Name}', which does not declare [Owns] on '{parameter.Name}'"));
                }

                break;
        }
    }

    /// <summary>Claiming a local or an [Owns] parameter is a plain give of a value you own, not an assertion.</summary>
    private static bool IsAlreadyOwned(IOperation? claimed)
        => claimed is ILocalReferenceOperation
           || (claimed is IParameterReferenceOperation parameter && OwnershipModel.IsOwnsParameter(parameter.Parameter));

    private static string Describe(IOperation? operation)
        => operation switch
        {
            IInvocationOperation call => $"'{call.TargetMethod.Name}'",
            IAwaitOperation { Operation: var awaited } => Describe(OperationHelpers.Unwrap(awaited)),
            IPropertyReferenceOperation property => $"'{property.Property.Name}'",
            _ => "an expression",
        };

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
                    ? $"field '{field.Field.Name}' is owned by its object; use Own.Take(ref {field.Field.Name}) to take it out"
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
