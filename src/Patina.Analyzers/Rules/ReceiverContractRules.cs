using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// The receiver contracts <c>[Consuming]</c> and <c>[return: This]</c>. PAT027: <c>[Consuming]</c> where it cannot
/// apply. PAT028: a <c>[Consuming]</c> call on a receiver that is only borrowed. PAT029: a <c>[return: This]</c> method
/// that does not return its receiver. PAT030: an override or implementation that breaks an inherited <c>[return: This]</c>.
/// PAT031: both attributes on one method. The gives themselves (use after consume, the obligation on <c>this</c> inside
/// a <c>[Consuming]</c> method) are judged by the dataflow.
/// </summary>
internal static class ReceiverContractRules
{
    /// <summary>PAT027, PAT029 (signature), and PAT031 on a method declaration.</summary>
    public static void AnalyzeMethod(SymbolAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
        => CheckDeclaration((IMethodSymbol)context.Symbol, model, tracking, context.ReportDiagnostic);

    /// <summary>The same on a local function, which no symbol action reaches: a contract there has no effect.</summary>
    public static void AnalyzeLocalFunction(OperationAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
        => CheckDeclaration(((ILocalFunctionOperation)context.Operation).Symbol, model, tracking, context.ReportDiagnostic);

    private static void CheckDeclaration(IMethodSymbol method, OwnershipModel model, DisposableTracking tracking, Action<Diagnostic> report)
    {
        var attributes = method.GetAttributes();
        var consumes = FindAttribute(attributes, PatinaNames.Consuming);
        var returns = FindAttribute(method.GetReturnTypeAttributes(), PatinaNames.ReturnsReceiver);
        if (consumes is null && returns is null)
        {
            return;
        }

        var location = method.Locations.Length > 0 ? method.Locations[0] : Location.None;
        if (consumes is not null && returns is not null)
        {
            report(Diagnostic.Create(Descriptors.PAT031_ConsumingAndReturnsReceiver, AttributeLocation(consumes, location), method.Name));
        }
        else if (consumes is not null)
        {
            var reason = method.IsStatic
                ? "it is static, so there is no receiver to consume"
                : method.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation)
                    ? "only an ordinary instance method can consume its receiver"
                    : !model.IsTracked(method.ContainingType, tracking)
                        ? $"'{method.ContainingType.Name}' is not tracked by Patina, so its values have no owner to give them away; mark it [Owned] or make it disposable"
                        : null;
            if (reason is not null)
            {
                report(Diagnostic.Create(Descriptors.PAT027_InvalidConsuming, AttributeLocation(consumes, location), method.Name, reason));
            }
        }

        if (returns is not null)
        {
            var reason = method.IsStatic
                ? "is static, so there is no receiver to return"
                : method.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation)
                    ? "is not an ordinary method; only a method call carries its receiver through"
                : method.ReturnsVoid
                    ? "returns void; it must return its receiver"
                    : !IsReceiverType(method.ReturnType, method.ContainingType)
                        ? $"returns '{method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}', which is not '{method.ContainingType.Name}' or a base type or interface of it"
                        : null;
            if (reason is not null)
            {
                report(Diagnostic.Create(Descriptors.PAT029_ReturnsReceiverViolated, location, method.Name, reason));
            }
        }
    }

    /// <summary>
    /// PAT029 (body) and PAT030: a return in a method that must return its receiver, by its own <c>[return: This]</c>
    /// or by one it overrides or implements. Abstract and interface methods have no returns to check.
    /// </summary>
    public static void AnalyzeReturn(OperationAnalysisContext context)
    {
        var operation = (IReturnOperation)context.Operation;
        if (context.ContainingSymbol is not IMethodSymbol { IsStatic: false, ReturnsVoid: false, MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation } method
            || InNestedFunction(operation)
            || IsThis(operation.ReturnedValue)
            || OperationHelpers.Unwrap(operation.ReturnedValue) is IThrowOperation)
        {
            return;
        }

        var returned = operation.ReturnedValue is { } value ? OperationHelpers.Abbreviate(value.Syntax.ToString()) : "nothing";
        var location = operation.ReturnedValue?.Syntax.GetLocation() ?? operation.Syntax.GetLocation();
        if (OwnershipModel.HasPatinaAttribute(method.GetReturnTypeAttributes(), PatinaNames.ReturnsReceiver))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Descriptors.PAT029_ReturnsReceiverViolated,
                location,
                method.Name,
                $"must return 'this' on every path, but returns '{returned}'"));
            return;
        }

        if (OwnershipModel.FindInheritedContract(method, PatinaNames.ReturnsReceiver) is { } contract)
        {
            var how = contract.ContainingType?.TypeKind == TypeKind.Interface ? "implements" : "overrides";
            context.ReportDiagnostic(Diagnostic.Create(
                Descriptors.PAT030_ReturnsReceiverNotSatisfied,
                location,
                method.Name,
                how,
                contract.ContainingType?.Name + "." + contract.Name,
                returned));
        }
    }

    /// <summary>PAT028: a <c>[Consuming]</c> call whose receiver is borrowed.</summary>
    public static void AnalyzeInvocation(OperationAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (invocation.Instance is null || invocation.IsImplicit)
        {
            return;
        }

        var ownership = model.GetMethodOwnership(invocation.TargetMethod, tracking);
        if (!ownership.Consuming)
        {
            return;
        }

        var receiver = OperationHelpers.ResolveConditionalInstance(invocation.Instance);
        string? through = null;
        for (var depth = 0; depth < 32 && receiver is IInvocationOperation { Instance: { } inner } chained
                                       && model.GetMethodOwnership(chained.TargetMethod, tracking).ReturnsReceiver; depth++)
        {
            through ??= chained.TargetMethod.Name;
            receiver = OperationHelpers.ResolveConditionalInstance(inner);
        }

        var reason = DescribeBorrow(receiver, through, context.ContainingSymbol);
        if (reason is not null)
        {
            // What a fix can do: start the chain from Own.Give(local), or take the parameter with [Owns].
            ImmutableDictionary<string, string?>? properties = null;
            Location[]? additional = null;
            if (through is not null && receiver is ILocalReferenceOperation)
            {
                properties = ImmutableDictionary<string, string?>.Empty.Add(Descriptors.BorrowKindProperty, Descriptors.BorrowKindChain);
                additional = new[] { receiver.Syntax.GetLocation() };
            }
            else if (through is null && receiver is IParameterReferenceOperation { Parameter.RefKind: RefKind.None })
            {
                properties = ImmutableDictionary<string, string?>.Empty.Add(Descriptors.BorrowKindProperty, Descriptors.BorrowKindParameter);
            }

            context.ReportDiagnostic(Diagnostic.Create(
                Descriptors.PAT028_ConsumedReceiverIsBorrowed,
                invocation.Instance.Syntax.GetLocation(),
                additional,
                properties,
                invocation.TargetMethod.Name,
                reason));
        }
    }

    /// <summary>Why the receiver (the root of a <c>[return: This]</c> chain, if <paramref name="through"/> is set) is a borrow; null when it is owned.</summary>
    private static string? DescribeBorrow(IOperation? receiver, string? through, ISymbol containing)
    {
        switch (receiver)
        {
            case IParameterReferenceOperation { Parameter: var parameter }:
                if (parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction })
                {
                    return null; // lambda parameters: unknown ownership, as for PAT007
                }

                if (parameter.RefKind is RefKind.In or RefKind.Ref or RefKind.Out or RefKind.RefReadOnlyParameter)
                {
                    return $"'{parameter.Name}' is a '{RefKindName(parameter.RefKind)}' parameter, a borrow of the caller's value";
                }

                if (!OwnershipModel.IsOwnsParameter(parameter))
                {
                    return $"'{parameter.Name}' is a parameter this method only borrows; declare it [Owns] to take ownership";
                }

                return through is null ? null : ChainBorrow(through, parameter.Name);

            case ILocalReferenceOperation { Local: var local }:
                return through is null ? null : ChainBorrow(through, local.Name);

            case IFieldReferenceOperation { Field: var field }:
                return $"field '{field.Name}' still belongs to its object; take it out first with Own.Take(ref {field.Name})";

            case IPropertyReferenceOperation { Property: var property }:
                return $"property '{property.Name}' still belongs to its object; take the value out of it first";

            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }:
                if (through is not null)
                {
                    return ChainBorrow(through, "this");
                }

                return containing is IMethodSymbol method && OwnershipModel.IsConsuming(method)
                    ? null
                    : $"'this' is only borrowed in '{containing.Name}'; mark '{containing.Name}' [Consuming] to take ownership of its receiver";

            default:
                return null; // a temporary: new, a call's result, Own.Give/Take
        }
    }

    private static string ChainBorrow(string method, string root)
        => $"'{method}' returns its receiver ([return: This]), so its result is a borrow of '{root}'; consume '{root}' itself, or start the chain from Own.Give({root})";

    private static string RefKindName(RefKind kind)
        => kind switch
        {
            RefKind.In => "in",
            RefKind.Ref => "ref",
            RefKind.Out => "out",
            _ => "ref readonly",
        };

    /// <summary>The containing type itself, one of its base types or interfaces, or a type parameter constrained to one (<c>TSelf</c>).</summary>
    private static bool IsReceiverType(ITypeSymbol returnType, INamedTypeSymbol containing)
    {
        if (returnType is ITypeParameterSymbol typeParameter)
        {
            foreach (var constraint in typeParameter.ConstraintTypes)
            {
                if (constraint is INamedTypeSymbol named && (IsReceiverType(named, containing) || Inherits(named, containing)))
                {
                    return true;
                }
            }

            return false;
        }

        return Inherits(containing, returnType);
    }

    /// <summary>Whether <paramref name="type"/> is <paramref name="candidate"/> or derives from or implements it.</summary>
    private static bool Inherits(ITypeSymbol type, ITypeSymbol candidate)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, candidate))
            {
                return true;
            }
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(@interface, candidate))
            {
                return true;
            }
        }

        return candidate.SpecialType == SpecialType.System_Object;
    }

    private static bool IsThis(IOperation? value)
        => OperationHelpers.Unwrap(value) is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };

    /// <summary>Whether the return belongs to a lambda or local function rather than to the method itself.</summary>
    private static bool InNestedFunction(IOperation operation)
    {
        for (var current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return true;
            }
        }

        return false;
    }

    private static AttributeData? FindAttribute(System.Collections.Immutable.ImmutableArray<AttributeData> attributes, string name)
    {
        foreach (var attribute in attributes)
        {
            if (OwnershipModel.IsPatinaAttribute(attribute, name))
            {
                return attribute;
            }
        }

        return null;
    }

    private static Location AttributeLocation(AttributeData attribute, Location fallback)
        => attribute.ApplicationSyntaxReference?.GetSyntax() is AttributeSyntax syntax ? syntax.GetLocation() : fallback;
}
