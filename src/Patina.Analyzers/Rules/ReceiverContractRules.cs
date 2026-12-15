using System.Collections.Generic;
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
/// PAT031: both attributes on one method. The moves themselves (use after consume, the obligation on <c>this</c> inside
/// a <c>[Consuming]</c> method) are judged by the dataflow.
/// </summary>
internal static class ReceiverContractRules
{
    /// <summary>PAT027, PAT029 (signature), and PAT031 on a method declaration.</summary>
    public static void AnalyzeMethod(SymbolAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
    {
        var method = (IMethodSymbol)context.Symbol;
        AnalyzeMovedSignature(context, model, tracking, method);
        var attributes = method.GetAttributes();
        var consumes = FindAttribute(attributes, PatinaNames.Consuming);
        var returns = FindAttribute(method.GetReturnTypeAttributes(), PatinaNames.ReturnsThis);
        if (consumes is null && returns is null)
        {
            return;
        }

        var location = method.Locations.Length > 0 ? method.Locations[0] : Location.None;
        if (consumes is not null && returns is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.PAT031_ConsumingAndReturnsThis, AttributeLocation(consumes, location), method.Name));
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
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.PAT027_InvalidConsuming, AttributeLocation(consumes, location), method.Name, reason));
            }
        }

        if (returns is not null)
        {
            var reason = method.IsStatic
                ? "is static, so there is no receiver to return"
                : method.ReturnsVoid
                    ? "returns void; it must return its receiver"
                    : !IsReceiverType(method.ReturnType, method.ContainingType)
                        ? $"returns '{method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}', which is not '{method.ContainingType.Name}' or a base type or interface of it"
                        : null;
            if (reason is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.PAT029_ReturnsThisViolated, location, method.Name, reason));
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
        if (operation.Kind != OperationKind.Return
            || context.ContainingSymbol is not IMethodSymbol { IsStatic: false, ReturnsVoid: false, MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation } method
            || InNestedFunction(operation)
            || IsThis(operation.ReturnedValue)
            || OperationHelpers.Unwrap(operation.ReturnedValue) is IThrowOperation)
        {
            return;
        }

        var returned = operation.ReturnedValue is { } value ? Abbreviate(value.Syntax.ToString()) : "nothing";
        var location = operation.ReturnedValue?.Syntax.GetLocation() ?? operation.Syntax.GetLocation();
        if (OwnershipModel.HasPatinaAttribute(method.GetReturnTypeAttributes(), PatinaNames.ReturnsThis))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Descriptors.PAT029_ReturnsThisViolated,
                location,
                method.Name,
                $"must return 'this' on every path, but returns '{returned}'"));
            return;
        }

        if (OwnershipModel.FindInheritedContract(method, PatinaNames.ReturnsThis) is { } contract)
        {
            var how = contract.ContainingType?.TypeKind == TypeKind.Interface ? "implements" : "overrides";
            context.ReportDiagnostic(Diagnostic.Create(
                Descriptors.PAT030_ReturnsThisNotSatisfied,
                location,
                method.Name,
                how,
                contract.ContainingType?.Name + "." + contract.Name,
                returned));
        }
    }

    /// <summary>PAT041 (signature): <c>[return: Given]</c> on a method that can't be a clearing move.</summary>
    private static void AnalyzeMovedSignature(SymbolAnalysisContext context, OwnershipModel model, DisposableTracking tracking, IMethodSymbol method)
    {
        var moved = FindAttribute(method.GetReturnTypeAttributes(), PatinaNames.Given);
        if (moved is null)
        {
            return;
        }

        var type = method.ContainingType;
        var reason = method.IsStatic
            ? "is static, so there is no receiver to give away"
            : method.MethodKind != MethodKind.Ordinary
                ? "must be an ordinary instance method"
                : type is not { IsValueType: true }
                    ? $"belongs to '{type?.Name}', which is not a struct: a class method can't empty the caller's variable; use Own.Give(ref x)"
                    : !model.IsTracked(type, tracking)
                        ? $"belongs to '{type.Name}', which Patina doesn't track; mark it [Owned]"
                        : !SymbolEqualityComparer.Default.Equals(method.ReturnType.OriginalDefinition, type.OriginalDefinition)
                            ? $"returns '{method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'; it must return '{type.Name}', the value it gives away"
                            : method.IsReadOnly || type.IsReadOnly
                                ? "is readonly, so it can't clear its receiver"
                                : null;
        if (reason is not null)
        {
            var location = method.Locations.Length > 0 ? method.Locations[0] : Location.None;
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.PAT041_InvalidGivenMethod, location, method.Name, reason));
        }
    }

    /// <summary>
    /// PAT041 (body): a <c>[return: Given]</c> method must leave its receiver default on every path that returns:
    /// <c>this = default;</c> or <c>Own.Take(ref this)</c>. Paths that throw don't return, so they don't count.
    /// </summary>
    public static void AnalyzeMovedBody(OperationBlockAnalysisContext context)
    {
        if (context.OwningSymbol is not IMethodSymbol { IsStatic: false, ContainingType.IsValueType: true } method
            || FindAttribute(method.GetReturnTypeAttributes(), PatinaNames.Given) is null)
        {
            return;
        }

        foreach (var block in context.OperationBlocks)
        {
            var root = block;
            while (root.Parent is not null)
            {
                root = root.Parent;
            }

            if (root is not IMethodBodyOperation)
            {
                continue;
            }

            var graph = context.GetControlFlowGraph(block);
            if (ExitReachableWithoutClearing(graph))
            {
                var location = method.Locations.Length > 0 ? method.Locations[0] : Location.None;
                context.ReportDiagnostic(Diagnostic.Create(
                    Descriptors.PAT041_InvalidGivenMethod,
                    location,
                    method.Name,
                    "does not assign 'this = default' on every path, so the caller's variable may keep the value it handed out"));
            }

            return;
        }
    }

    /// <summary>Whether some path from the entry reaches the exit without passing a block that clears <c>this</c>.</summary>
    private static bool ExitReachableWithoutClearing(Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph graph)
    {
        var blocks = graph.Blocks;
        var visited = new bool[blocks.Length];
        var pending = new Stack<Microsoft.CodeAnalysis.FlowAnalysis.BasicBlock>();
        pending.Push(blocks[0]);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (visited[current.Ordinal])
            {
                continue;
            }

            visited[current.Ordinal] = true;
            if (current.Kind == Microsoft.CodeAnalysis.FlowAnalysis.BasicBlockKind.Exit)
            {
                return true;
            }

            if (ClearsThis(current))
            {
                continue;
            }

            if (current.FallThroughSuccessor?.Destination is { } next)
            {
                pending.Push(next);
            }

            if (current.ConditionalSuccessor?.Destination is { } branch)
            {
                pending.Push(branch);
            }
        }

        return false;
    }

    private static bool ClearsThis(Microsoft.CodeAnalysis.FlowAnalysis.BasicBlock block)
    {
        foreach (var operation in block.Operations)
        {
            foreach (var node in operation.DescendantsAndSelf())
            {
                switch (node)
                {
                    case ISimpleAssignmentOperation { Target: IInstanceReferenceOperation, Value: var value }
                        when OperationHelpers.Unwrap(value) is IDefaultValueOperation:
                        return true;
                    case IInvocationOperation invocation
                        when OwnershipModel.GetOwnHelper(invocation.TargetMethod) is OwnHelper.Take or OwnHelper.Give
                             && invocation.Arguments.Length == 1
                             && invocation.Arguments[0].Parameter?.RefKind == RefKind.Ref
                             && OperationHelpers.Unwrap(invocation.Arguments[0].Value) is IInstanceReferenceOperation:
                        return true;
                }
            }
        }

        if (block.BranchValue is { } branchValue)
        {
            foreach (var node in branchValue.DescendantsAndSelf())
            {
                if (node is IInvocationOperation invocation
                    && OwnershipModel.GetOwnHelper(invocation.TargetMethod) is OwnHelper.Take or OwnHelper.Give
                    && invocation.Arguments.Length == 1
                    && invocation.Arguments[0].Parameter?.RefKind == RefKind.Ref
                    && OperationHelpers.Unwrap(invocation.Arguments[0].Value) is IInstanceReferenceOperation)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>PAT028: a <c>[Consuming]</c> call, or a clearing <c>x.Give()</c>, whose receiver is borrowed.</summary>
    public static void AnalyzeInvocation(OperationAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (invocation.Instance is null || invocation.IsImplicit)
        {
            return;
        }

        var ownership = model.GetMethodOwnership(invocation.TargetMethod, tracking);
        if (ownership.GivesReceiver)
        {
            var moveReason = DescribeMoveSource(OperationHelpers.Unwrap(invocation.Instance));
            if (moveReason is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    Descriptors.PAT028_ConsumedReceiverIsBorrowed,
                    invocation.Instance.Syntax.GetLocation(),
                    invocation.TargetMethod.Name,
                    moveReason));
            }

            return;
        }

        if (!ownership.Consuming)
        {
            return;
        }

        var receiver = OperationHelpers.ResolveConditionalInstance(invocation.Instance);
        string? through = null;
        for (var depth = 0; depth < 32 && receiver is IInvocationOperation { Instance: { } inner } chained
                                       && model.GetMethodOwnership(chained.TargetMethod, tracking).ReturnsThis; depth++)
        {
            through ??= chained.TargetMethod.Name;
            receiver = OperationHelpers.ResolveConditionalInstance(inner);
        }

        var reason = DescribeBorrow(receiver, through, context.ContainingSymbol);
        if (reason is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Descriptors.PAT028_ConsumedReceiverIsBorrowed,
                invocation.Instance.Syntax.GetLocation(),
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

    /// <summary>
    /// Why <c>x.Give()</c> can't move out of <paramref name="receiver"/>: it is only borrowed, or the call would run on a
    /// defensive copy and leave the original holding the value. Null when the move is sound: an owned local or
    /// parameter, a <c>ref</c> parameter, a mutable field (like <c>Own.Take(ref _field)</c>), or a temporary.
    /// </summary>
    private static string? DescribeMoveSource(IOperation? receiver)
    {
        switch (receiver)
        {
            case IParameterReferenceOperation { Parameter: var parameter }:
                if (parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction })
                {
                    return null;
                }

                if (parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter)
                {
                    return $"'{parameter.Name}' is a '{RefKindName(parameter.RefKind)}' parameter: giving it away would empty a copy and leave the caller's value in place";
                }

                if (parameter.RefKind is RefKind.Ref or RefKind.Out)
                {
                    return null; // moves out of the caller's variable, as Own.Take(ref p) would
                }

                return OwnershipModel.IsOwnsParameter(parameter)
                    ? null
                    : $"'{parameter.Name}' is a parameter this method only borrows; declare it [Owns] to take ownership";

            case IFieldReferenceOperation { Field: var field }:
                return field.IsReadOnly
                    ? $"field '{field.Name}' is readonly: giving it away would empty a copy and leave the field holding the value"
                    : null;

            case IPropertyReferenceOperation { Property: var property }:
                // A 'ref' return (RentedArray<T>'s indexer) is the storage itself; a value or 'ref readonly' return is a copy.
                return property.ReturnsByRef
                    ? null
                    : $"{(property.IsIndexer ? "the indexer" : $"property '{property.Name}'")} returns a copy: giving it away would empty the copy and leave the stored value in place";

            default:
                return null; // a local, 'this', a temporary, a 'ref' return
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

    private static string Abbreviate(string text)
    {
        text = string.Join(" ", text.Split(new[] { ' ', '\t', '\r', '\n' }, System.StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= 48 ? text : text.Substring(0, 45) + "...";
    }
}
