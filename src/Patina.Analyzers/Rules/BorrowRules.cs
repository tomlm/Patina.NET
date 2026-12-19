using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT007: a method releases a value it only borrowed. Borrowed means an unannotated parameter of a tracked
/// type (lambda parameters excluded), a <c>[Borrowed]</c> field, or a non-<c>[Owns]</c> field of a tracked
/// type in an ownership-aware type. Compiler-generated disposal (<c>using (parameter)</c>) is not reported.
/// </summary>
internal static class BorrowRules
{
    public static void AnalyzeInvocation(OperationAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (invocation.IsImplicit || OwnershipModel.GetOwnHelper(invocation.TargetMethod) != OwnHelper.None)
        {
            return;
        }

        var ownership = model.GetMethodOwnership(invocation.TargetMethod, tracking);
        if (ownership.ReleasesReceiver)
        {
            Check(context, model, tracking, invocation.Instance);
        }

        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is { } parameter
                && ownership.GetParameter(parameter.Ordinal).Kind is ParameterOwnershipKind.Releases)
            {
                Check(context, model, tracking, argument.Value);
            }
        }
    }

    private static void Check(OperationAnalysisContext context, OwnershipModel model, DisposableTracking tracking, IOperation? released)
    {
        var operation = OperationHelpers.ResolveConditionalInstance(released);
        ISymbol? borrowed = operation switch
        {
            IParameterReferenceOperation parameter when IsBorrowedParameter(model, tracking, parameter.Parameter)
                && !IsCleanupOnFailure(context, model, tracking, parameter.Parameter) => parameter.Parameter,
            IFieldReferenceOperation { Instance: IInstanceReferenceOperation } field when IsBorrowedMember(model, tracking, field.Field, field.Field.Type) => field.Field,
            IPropertyReferenceOperation { Instance: IInstanceReferenceOperation, Arguments.Length: 0 } property when IsBorrowedMember(model, tracking, property.Property, property.Property.Type) => property.Property,
            _ => null,
        };

        if (borrowed is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.PAT007_BorrowedValueReleased, operation!.Syntax.GetLocation(), borrowed.Name));
        }
    }

    /// <summary>
    /// A parameter released just before the method throws, in a method whose callers Patina all sees, with no written
    /// <c>[Borrowed]</c>: cleanup on failure. The caller keeps the value on success (inference doesn't make it
    /// <c>[Owns]</c>), and paths that end in a throw aren't judged. A public method's callers can't see that contract, so it
    /// is still reported there.
    /// </summary>
    private static bool IsCleanupOnFailure(OperationAnalysisContext context, OwnershipModel model, DisposableTracking tracking, IParameterSymbol parameter)
        => parameter.ContainingSymbol is IMethodSymbol method
           && !OwnershipModel.HasPatinaAttribute(parameter.GetAttributes(), PatinaNames.Borrowed)
           && model.GetInference(tracking).IsInferable(method)
           && OperationHelpers.AlwaysThrowsAfter(context.Operation);

    private static bool IsBorrowedParameter(OwnershipModel model, DisposableTracking tracking, IParameterSymbol parameter)
        => model.IsTracked(parameter.Type, tracking) && model.IsBorrowedParameter(parameter, tracking);

    private static bool IsBorrowedMember(OwnershipModel model, DisposableTracking tracking, ISymbol member, ITypeSymbol type)
    {
        if (OwnershipModel.IsOwnsMember(member))
        {
            return false;
        }

        if (OwnershipModel.HasPatinaAttribute(member.GetAttributes(), PatinaNames.Borrowed))
        {
            return true;
        }

        return model.IsOwnershipAware(member.ContainingType) && model.IsTracked(type, tracking);
    }
}
