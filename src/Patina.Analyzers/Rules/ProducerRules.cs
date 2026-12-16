using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// Rules for freshly produced owned values that never reach a local (locals are judged by the dataflow):
/// PAT005 when one is stored straight into unowned storage (<c>_cache.Add(File.OpenRead(path))</c>, a field
/// initializer), and PAT008 when one is discarded (an expression statement, <c>_ =</c>, a temporary that is
/// only borrowed).
/// </summary>
internal static class ProducerRules
{
    public static void AnalyzeProducer(OperationAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
        => Analyze(context.Operation, context.ReportDiagnostic, model, tracking);

    /// <summary>
    /// <c>Grow([1, 2])</c>, <c>_cache = [x]</c>: a collection expression of a tracked type is a producer like <c>new</c>.
    /// A syntax action, because the analyzer builds against Roslyn 4.8, which has no collection-expression operation kind.
    /// </summary>
    public static void AnalyzeCollectionExpression(SyntaxNodeAnalysisContext context, OwnershipModel model, DisposableTracking tracking)
    {
        if (context.SemanticModel.GetOperation(context.Node, context.CancellationToken) is not { } expression)
        {
            return;
        }

        // The type may sit on the conversion to the target rather than on the expression itself.
        var producer = expression.Parent is IConversionOperation conversion && Producers.IsTrackedCollectionExpression(model, tracking, conversion)
            ? conversion
            : expression;
        if (Producers.IsTrackedCollectionExpression(model, tracking, producer))
        {
            Analyze(producer, context.ReportDiagnostic, model, tracking);
        }
    }

    private static void Analyze(IOperation producer, Action<Diagnostic> report, OwnershipModel model, DisposableTracking tracking)
    {

        // _byId.TryRemove(id, out _) on an [Owns] collection, TryOpen(p, out _) on an [Owned] out: what came out is dropped.
        if (producer is IInvocationOperation call && Storage.HasOwnedOut(call, model, tracking))
        {
            foreach (var argument in call.Arguments)
            {
                if (Storage.IsOwnedOut(argument, model, tracking) && OperationHelpers.Unwrap(argument.Value) is IDiscardOperation)
                {
                    report(Diagnostic.Create(
                        Descriptors.PAT008_OwnershipDiscarded,
                        argument.Syntax.GetLocation(),
                        OperationHelpers.Abbreviate(call.Syntax.ToString())));
                }
            }

            if (Storage.IsOwnedOutRemoval(call))
            {
                return;
            }
        }

        // 'Own.Give(x);': x is emptied and its value thrown away, whatever x held.
        if (producer is IInvocationOperation { Arguments.Length: 1 } give
            && OwnershipModel.GetOwnHelper(give.TargetMethod) == OwnHelper.Give
            && OperationHelpers.Unwrap(give.Arguments[0].Value) is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation
            && Judge(model, tracking, producer).Verdict == Verdict.Discarded)
        {
            report(Diagnostic.Create(
                Descriptors.PAT008_OwnershipDiscarded,
                producer.Syntax.GetLocation(),
                OperationHelpers.Abbreviate(producer.Syntax.ToString())));
            return;
        }

        if (Producers.Classify(model, tracking, producer) == ReturnOwnership.Borrowed)
        {
            return;
        }

        var (verdict, destination) = Judge(model, tracking, producer);
        switch (verdict)
        {
            case Verdict.Escapes:
                report(Diagnostic.Create(
                    Descriptors.PAT005_EscapesToUnownedStorage,
                    producer.Syntax.GetLocation(),
                    OperationHelpers.Abbreviate(producer.Syntax.ToString()),
                    destination));
                break;

            case Verdict.Discarded:
                report(Diagnostic.Create(
                    Descriptors.PAT008_OwnershipDiscarded,
                    producer.Syntax.GetLocation(),
                    OperationHelpers.Abbreviate(producer.Syntax.ToString())));
                break;
        }
    }

    private enum Verdict
    {
        Fine,
        Escapes,
        Discarded,
    }

    private static (Verdict Verdict, string Destination) Judge(OwnershipModel model, DisposableTracking tracking, IOperation producer)
    {
        var child = producer;
        var parent = producer.Parent;
        // Through what passes the value on: parentheses, conversions, '??', the arms of '?:' and of a switch expression.
        while (parent is IConversionOperation { Conversion.IsUserDefined: false } or IParenthesizedOperation or ICoalesceOperation
               || (parent is IConditionalOperation conditional && conditional.Condition != child)
               || (parent is ISwitchExpressionArmOperation arm && arm.Value == child)
               || (parent is ISwitchExpressionOperation switchExpression && switchExpression.Value != child))
        {
            child = parent;
            parent = parent.Parent;
        }

        string description;
        switch (parent)
        {
            case IExpressionStatementOperation:
                return (Verdict.Discarded, string.Empty);

            case ISimpleAssignmentOperation assignment when assignment.Value == child:
                if (assignment.Target is IDiscardOperation)
                {
                    return (Verdict.Discarded, string.Empty);
                }

                return Storage.Classify(assignment.Target, model, out description) == StoreKind.Unowned
                    ? (Verdict.Escapes, description)
                    : (Verdict.Fine, string.Empty);

            case IFieldInitializerOperation initializer:
                foreach (var field in initializer.InitializedFields)
                {
                    if (Storage.ClassifyField(field, model, out description) == StoreKind.Unowned)
                    {
                        return (Verdict.Escapes, description);
                    }
                }

                return (Verdict.Fine, string.Empty);

            case IPropertyInitializerOperation initializer:
                foreach (var property in initializer.InitializedProperties)
                {
                    if (Storage.ClassifyProperty(property, model, out description) == StoreKind.Unowned)
                    {
                        return (Verdict.Escapes, description);
                    }
                }

                return (Verdict.Fine, string.Empty);

            case IArgumentOperation argument:
                // Own.Give(...) as an argument is the caller saying "the callee takes it", even if the callee
                // does not declare [Owns] (an unannotated library). Trust it, like Own.Escape.
                if (producer is IInvocationOperation explicitGive && OwnershipModel.GetOwnHelper(explicitGive.TargetMethod) == OwnHelper.Give)
                {
                    return (Verdict.Fine, string.Empty);
                }

                return JudgeArgument(model, tracking, argument);

            case IArrayInitializerOperation { Parent: IArrayCreationOperation { IsImplicit: false } }:
                return (Verdict.Escapes, "an array element");

            // [File.OpenRead(p)]: a collection expression's element, like an array initializer's.
            case { Kind: OperationKind.None, Syntax: CollectionExpressionSyntax }:
                return (Verdict.Escapes, "a collection element");

            // var (a, b) = (File.OpenRead(p), ...): deconstructed, the element goes to its target, as an assignment's value does.
            case ITupleOperation tuple when DeconstructionTarget(tuple, child) is { } target:
                if (target is IDiscardOperation)
                {
                    return (Verdict.Discarded, string.Empty);
                }

                return Storage.Classify(target, model, out description) == StoreKind.Unowned
                    ? (Verdict.Escapes, description)
                    : (Verdict.Fine, string.Empty);

            // (File.OpenRead(p), 1): kept in a tuple local, where nothing follows it. Returned or passed on, it goes to the
            // caller or callee as before.
            case ITupleOperation tuple:
                return OperationHelpers.GetConsumer(tuple, out _) is IReturnOperation or IArgumentOperation
                    ? (Verdict.Fine, string.Empty)
                    : (Verdict.Escapes, "a tuple element");

            // A temporary used once and dropped: File.OpenRead(p).CopyTo(target), File.OpenRead(p).Length.
            case IInvocationOperation invocation when invocation.Instance == child:
                return JudgeReceiverCall(model, tracking, invocation, child);

            case IPropertyReferenceOperation property when property.Instance == child:
            case IFieldReferenceOperation field when field.Instance == child:
                return (Verdict.Discarded, string.Empty);

            // File.OpenRead(p)?.Length, File.OpenRead(p)?.Dispose(): the same, through '?.'.
            case IConditionalAccessOperation access when access.Operation == child:
                return access.WhenNotNull switch
                {
                    IInvocationOperation { Instance: IConditionalAccessInstanceOperation } call => JudgeReceiverCall(model, tracking, call, child),
                    IPropertyReferenceOperation { Instance: IConditionalAccessInstanceOperation }
                        or IFieldReferenceOperation { Instance: IConditionalAccessInstanceOperation } => (Verdict.Discarded, string.Empty),
                    _ => (Verdict.Fine, string.Empty),
                };

            default:
                return (Verdict.Fine, string.Empty);
        }
    }

    /// <summary>
    /// A call on an owned temporary: fine when the call releases or consumes it ([Consuming]), or carries it on (a
    /// [return: This] or fluent result is the temporary itself, judged where it goes in turn); otherwise it is dropped.
    /// </summary>
    private static (Verdict Verdict, string Destination) JudgeReceiverCall(OwnershipModel model, DisposableTracking tracking, IInvocationOperation invocation, IOperation receiver)
    {
        var callOwnership = model.GetMethodOwnership(invocation.TargetMethod, tracking);
        var releases = callOwnership.ReleasesReceiver || callOwnership.Consuming || callOwnership.ReturnsReceiver;
        var fluent = invocation.Type is { } returned && receiver.Type is { } receiverType
                     && (SymbolEqualityComparer.Default.Equals(returned, receiverType) || InheritsFrom(receiverType, returned));
        return releases || fluent ? (Verdict.Fine, string.Empty) : (Verdict.Discarded, string.Empty);
    }

    private static (Verdict Verdict, string Destination) JudgeArgument(OwnershipModel model, DisposableTracking tracking, IArgumentOperation argument)
    {
        if (argument.Parameter is not { } parameter || argument.Parent is null)
        {
            return (Verdict.Fine, string.Empty);
        }

        if (argument.Parent is IInvocationOperation helper && OwnershipModel.GetOwnHelper(helper.TargetMethod) != OwnHelper.None)
        {
            return (Verdict.Fine, string.Empty); // Own.Give/Escape/Forget decide
        }

        if (parameter.RefKind != RefKind.None || parameter.ContainingSymbol is not IMethodSymbol method)
        {
            return (Verdict.Fine, string.Empty);
        }

        if (model.IsCollectionStore(parameter))
        {
            // _items.Add(new Connection()) on an [Owns] collection: the collection takes it.
            return argument.Parent is IInvocationOperation store && Storage.GetOwnedCollection(store.Instance, out _) is not null
                ? (Verdict.Fine, string.Empty)
                : (Verdict.Escapes, "a collection");
        }

        var ownership = model.GetMethodOwnership(method, tracking);
        switch (ownership.GetParameter(parameter.Ordinal).Kind)
        {
            case ParameterOwnershipKind.Borrows:
                // Generic parameters (Task.FromResult) and params arrays may store the value: stay silent.
                if (parameter.OriginalDefinition.Type.TypeKind == TypeKind.TypeParameter || parameter.IsParams)
                {
                    return (Verdict.Fine, string.Empty);
                }

                return (Verdict.Discarded, string.Empty);

            default:
                return (Verdict.Fine, string.Empty);
        }
    }

    /// <summary>
    /// The target a deconstruction assigns <paramref name="element"/> to, when <paramref name="tuple"/> (or a tuple it is
    /// nested in) is the value of one: <c>var (a, b) = (x, y)</c>. Null otherwise.
    /// </summary>
    private static IOperation? DeconstructionTarget(ITupleOperation tuple, IOperation element)
    {
        IOperation current = tuple;
        while (current.Parent is ITupleOperation or IConversionOperation { IsImplicit: true })
        {
            current = current.Parent;
        }

        if (current.Parent is not IDeconstructionAssignmentOperation deconstruction || deconstruction.Value != current)
        {
            return null;
        }

        element = OperationHelpers.Unwrap(element)!;
        foreach (var (target, value) in OperationHelpers.DeconstructionPairs(deconstruction))
        {
            if (value == element)
            {
                return target;
            }
        }

        return null;
    }

    private static bool InheritsFrom(ITypeSymbol type, ITypeSymbol baseType)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }
        }

        return false;
    }
}
