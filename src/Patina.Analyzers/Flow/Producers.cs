using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Flow;

/// <summary>Recognizes expressions that produce a new owned value, independent of flow state.</summary>
internal static class Producers
{
    /// <summary>
    /// <c>new</c> of a tracked type, an owned-returning call, an awaited owned-returning async call,
    /// <c>Own.Move</c> of a producer, or <c>Own.Take</c> of owned storage.
    /// </summary>
    /// <param name="captures">Resolves flow captures when classifying control-flow-graph operations.</param>
    public static ReturnOwnership Classify(OwnershipModel model, DisposableTracking tracking, IOperation? operation, Func<CaptureId, ReturnOwnership>? captures = null)
    {
        operation = OperationHelpers.Unwrap(operation);
        switch (operation)
        {
            case IObjectCreationOperation creation:
                return model.IsTracked(creation.Type, tracking) ? ReturnOwnership.Owned : ReturnOwnership.Borrowed;

            // ': base(...)' / ': this(...)' runs a constructor on the object being built; only 'new' creates one.
            case IInvocationOperation { TargetMethod.MethodKind: MethodKind.Constructor }:
                return ReturnOwnership.Borrowed;

            case IInvocationOperation invocation:
                switch (OwnershipModel.GetOwnHelper(invocation.TargetMethod))
                {
                    case OwnHelper.Move:
                        // Own.Move(File.OpenRead(p)) is as owned as its argument; Own.Move(local) is decided by flow.
                        return invocation.Arguments.Length == 1 ? Classify(model, tracking, invocation.Arguments[0].Value, captures) : ReturnOwnership.Borrowed;
                    case OwnHelper.Claim:
                        return ReturnOwnership.Owned;
                    case OwnHelper.Take:
                        return invocation.Arguments.Length == 1 && IsOwnedStorage(model, tracking, invocation.Arguments[0].Value) ? ReturnOwnership.Owned : ReturnOwnership.Borrowed;
                    case OwnHelper.None:
                        var ownership = model.GetMethodOwnership(invocation.TargetMethod, tracking);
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
