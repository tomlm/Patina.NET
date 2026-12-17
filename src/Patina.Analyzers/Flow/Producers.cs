using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Flow;

/// <summary>Recognizes expressions that produce a new owned value, independent of flow state.</summary>
internal static class Producers
{
    /// <summary>
    /// <c>new</c> of a tracked type, a collection expression of a tracked type, an owned-returning call, an awaited owned-returning async call,
    /// <c>Own.Give</c> of a producer, <c>Own.Take</c> of owned storage, or a <c>[return: This]</c> call on any of these.
    /// </summary>
    /// <param name="captures">Resolves flow captures when classifying control-flow-graph operations.</param>
    public static ReturnOwnership Classify(OwnershipModel model, DisposableTracking tracking, IOperation? operation, Func<CaptureId, ReturnOwnership>? captures = null)
    {
        if (IsTrackedCollectionExpression(model, tracking, operation))
        {
            return ReturnOwnership.Owned;
        }

        operation = OperationHelpers.Unwrap(operation);
        switch (operation)
        {
            case IObjectCreationOperation creation:
                if (!model.IsTracked(creation.Type, tracking))
                {
                    return ReturnOwnership.Borrowed;
                }

                // new SafeFileHandle(raw, ownsHandle: false): a handle wrapper that doesn't own its handle releases nothing.
                if (OwnsNoHandle(creation))
                {
                    return ReturnOwnership.Borrowed;
                }

                // new StreamReader(borrowed): a wrapper over something it does not get to own owns nothing.
                return model.IsWrapper(creation.Type) && !WrapsOwned(model, tracking, creation, captures)
                    ? ReturnOwnership.Borrowed
                    : ReturnOwnership.Owned;

            // ': base(...)' / ': this(...)' runs a constructor on the object being built; only 'new' creates one.
            case IInvocationOperation { TargetMethod.MethodKind: MethodKind.Constructor }:
                return ReturnOwnership.Borrowed;

            case IInvocationOperation invocation:
                switch (OwnershipModel.GetOwnHelper(invocation.TargetMethod))
                {
                    case OwnHelper.Give:
                        // Own.Give(File.OpenRead(p)) is as owned as its argument; Own.Give(local) is decided by flow.
                        // Own.Give(_field) clears owned storage, as Own.Take does.
                        if (invocation.Arguments.Length != 1)
                        {
                            return ReturnOwnership.Borrowed;
                        }

                        return IsOwnedStorage(model, tracking, invocation.Arguments[0].Value)
                            ? ReturnOwnership.Owned
                            : Classify(model, tracking, invocation.Arguments[0].Value, captures);
                    case OwnHelper.Claim:
                        return ReturnOwnership.Owned;
                    case OwnHelper.Take:
                        return invocation.Arguments.Length == 1 && IsOwnedStorage(model, tracking, invocation.Arguments[0].Value) ? ReturnOwnership.Owned : ReturnOwnership.Borrowed;
                    case OwnHelper.None:
                        if (Storage.ReturnsOwnedElement(invocation))
                        {
                            return ReturnOwnership.Owned; // _queue.Dequeue() on an [Owns] queue
                        }

                        var ownership = model.GetMethodOwnership(invocation.TargetMethod, tracking);
                        if (ownership.ReturnsReceiver)
                        {
                            // new Builder().Url("x") is the owned temporary itself; b.Url("x") is a borrow of b.
                            return invocation.Instance is { } receiver ? Classify(model, tracking, receiver, captures) : ReturnOwnership.Borrowed;
                        }

                        return ownership.ReturnIsAwaited ? ReturnOwnership.Borrowed : ownership.Returns;
                    default:
                        return ReturnOwnership.Borrowed;
                }

            case IAwaitOperation await:
                var awaited = OperationHelpers.Unwrap(await.Operation);
                if (awaited is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: { } configured })
                {
                    awaited = OperationHelpers.Unwrap(configured);
                }

                if (awaited is IInvocationOperation asyncCall)
                {
                    var asyncOwnership = model.GetMethodOwnership(asyncCall.TargetMethod, tracking);
                    return asyncOwnership.ReturnIsAwaited ? asyncOwnership.Returns : ReturnOwnership.Borrowed;
                }

                return ReturnOwnership.Borrowed;

            case IFlowCaptureReferenceOperation capture when captures is not null:
                return captures(capture.Id);

            default:
                return ReturnOwnership.Borrowed;
        }
    }

    /// <summary>
    /// <c>MyList&lt;int&gt; xs = [1, 2, 3];</c> (a <c>[CollectionBuilder]</c> type): like <c>new</c>, a collection expression always builds a new value,
    /// so one whose type is tracked is owned. Recognized by its syntax, because the analyzer builds against Roslyn 4.8,
    /// which has no <c>ICollectionExpressionOperation</c>; the type comes from the expression or the conversion to
    /// its target.
    /// </summary>
    /// <summary>
    /// A handle object constructed not to own its handle: an <c>ownsHandle</c> argument that is the constant
    /// <see langword="false"/>, the parameter every <c>SafeHandle</c> constructor that takes a handle uses.
    /// </summary>
    private static bool OwnsNoHandle(IObjectCreationOperation creation)
    {
        foreach (var argument in creation.Arguments)
        {
            if (argument.Parameter is { Name: "ownsHandle", Type.SpecialType: SpecialType.System_Boolean }
                && argument.Value.ConstantValue is { HasValue: true, Value: false })
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsTrackedCollectionExpression(OwnershipModel model, DisposableTracking tracking, IOperation? operation)
    {
        while (operation is IParenthesizedOperation or IConversionOperation { Conversion.IsUserDefined: false })
        {
            var target = operation.Type;
            operation = operation is IParenthesizedOperation parenthesized ? parenthesized.Operand : ((IConversionOperation)operation).Operand;
            if (operation?.Syntax is CollectionExpressionSyntax && operation.Type is null)
            {
                return model.IsTracked(target, tracking);
            }
        }

        return operation?.Syntax is CollectionExpressionSyntax && model.IsTracked(operation.Type, tracking);
    }

    /// <summary>
    /// Whether a wrapper's constructor takes ownership of something: an argument to an owning parameter (with a
    /// constant <c>leaveOpen</c> that does not keep it open) that is a fresh owned value, <c>Own.Give</c> of one, a
    /// plain local, or an <c>[Owns]</c> parameter. A <c>using</c> local, a borrowed parameter, a field, or a
    /// property stays with its owner.
    /// </summary>
    public static bool WrapsOwned(OwnershipModel model, DisposableTracking tracking, IObjectCreationOperation creation, Func<CaptureId, ReturnOwnership>? captures = null)
    {
        if (creation.Constructor is not { } constructor)
        {
            return true;
        }

        var ownership = model.GetMethodOwnership(constructor, tracking);
        foreach (var argument in creation.Arguments)
        {
            if (argument.Parameter is not { } parameter || !Takes(ownership.GetParameter(parameter.Ordinal), creation))
            {
                continue;
            }

            if (IsOwnedArgument(model, tracking, argument.Value, captures))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a wrapper argument is something the wrapper gets to own (see <see cref="WrapsOwned"/>).</summary>
    public static bool IsOwnedArgument(OwnershipModel model, DisposableTracking tracking, IOperation value, Func<CaptureId, ReturnOwnership>? captures = null)
    {
        switch (OperationHelpers.Unwrap(value))
        {
            case ILocalReferenceOperation local:
                return !OwnershipSyntax.IsUsingLocal(local.Local);
            case IParameterReferenceOperation parameterReference:
                return OwnershipModel.IsOwnsParameter(parameterReference.Parameter);
            case IInvocationOperation { Arguments.Length: 1 } give when OwnershipModel.GetOwnHelper(give.TargetMethod) == OwnHelper.Give:
                // Own.Give(x) empties even a 'using' local, so what it hands on is owned.
                return OperationHelpers.Unwrap(give.Arguments[0].Value) is ILocalReferenceOperation
                       || IsOwnedArgument(model, tracking, give.Arguments[0].Value, captures);
            case IFlowCaptureReferenceOperation:
                return true; // a ternary or coalesce: assume owned, as before
            case var other:
                return Classify(model, tracking, other, captures) != ReturnOwnership.Borrowed;
        }
    }

    private static bool Takes(ParameterOwnership parameter, IObjectCreationOperation creation)
    {
        switch (parameter.Kind)
        {
            case ParameterOwnershipKind.Owns:
                return true;
            case ParameterOwnershipKind.OwnsUnless:
            case ParameterOwnershipKind.OwnsIf:
                foreach (var sibling in creation.Arguments)
                {
                    if (sibling.Parameter?.Name == parameter.ConditionParameter
                        && sibling.Value.ConstantValue is { HasValue: true, Value: bool condition })
                    {
                        return parameter.Kind == ParameterOwnershipKind.OwnsUnless ? !condition : condition;
                    }
                }

                return true; // not a constant: assume it owns, as before
            default:
                return false;
        }
    }

    /// <summary>A field or property whose value the containing object owns (<c>[Owns]</c> or of a tracked type).</summary>
    private static bool IsOwnedStorage(OwnershipModel model, DisposableTracking tracking, IOperation? operation)
    {
        operation = OperationHelpers.Unwrap(operation);
        return operation switch
        {
            IFieldReferenceOperation field => OwnershipModel.IsOwnsMember(field.Field) || model.IsTracked(field.Type, tracking),
            IPropertyReferenceOperation property => OwnershipModel.IsOwnsMember(property.Property) || model.IsTracked(property.Type, tracking),
            _ => false,
        };
    }
}
