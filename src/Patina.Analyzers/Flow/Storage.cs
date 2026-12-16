using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Flow;

/// <summary>Where an assigned value is stored, from Patina's ownership point of view.</summary>
internal enum StoreKind : byte
{
    /// <summary>A local or parameter: flow analysis follows it.</summary>
    Variable,

    /// <summary>An <c>[Owns]</c> field or property of another object (or an element of its <c>[Owns]</c> collection): ownership goes there.</summary>
    OwnsMember,

    /// <summary>
    /// An <c>[Owns]</c> field or property of this object or a static, or an element of such an <c>[Owns]</c>
    /// collection: ownership goes to the object, and the variable keeps a borrow of the value.
    /// </summary>
    OwnedHere,

    /// <summary>
    /// A static, indexer, array element, or a field or property of an ownership-aware type, that does not own
    /// the value (PAT005). Fields of types that have not opted in (no <c>[Owned]</c>, no <c>[Owns]</c> member)
    /// are not judged, so adding Patina to an existing codebase does not flag every disposable field.
    /// </summary>
    Unowned,

    /// <summary>Somewhere Patina does not judge, such as a static readonly field (a process-lifetime singleton).</summary>
    Ignored,
}

internal static class Storage
{
    public static StoreKind Classify(IOperation? target, OwnershipModel model, out string description)
        => Classify(target, model, out description, out _);

    /// <summary>Also returns the owning member for <see cref="StoreKind.OwnsMember"/> and <see cref="StoreKind.OwnedHere"/>.</summary>
    public static StoreKind Classify(IOperation? target, OwnershipModel model, out string description, out ISymbol? owner)
    {
        description = string.Empty;
        owner = null;
        StoreKind kind;
        switch (OperationHelpers.Unwrap(target))
        {
            case ILocalReferenceOperation or IParameterReferenceOperation:
                return StoreKind.Variable;

            case IFieldReferenceOperation field:
                kind = ClassifyField(field.Field, model, out description);
                return Here(kind, field.Field, field.Instance, ref owner);

            case IPropertyReferenceOperation { Property.IsIndexer: true } indexer:
                return ClassifyElement(indexer.Instance, "a collection", out description, out owner);

            case IPropertyReferenceOperation property:
                kind = ClassifyProperty(property.Property, model, out description);
                return Here(kind, property.Property, property.Instance, ref owner);

            case IArrayElementReferenceOperation element:
                return ClassifyElement(element.ArrayReference, "an array element", out description, out owner);

            default:
                return StoreKind.Ignored;
        }

        static StoreKind Here(StoreKind kind, ISymbol member, IOperation? instance, ref ISymbol? owner)
        {
            if (kind != StoreKind.OwnsMember)
            {
                return kind;
            }

            owner = member.OriginalDefinition;
            return IsThisOrStatic(instance) ? StoreKind.OwnedHere : StoreKind.OwnsMember;
        }
    }

    /// <summary>
    /// The <c>[Owns]</c> collection member an expression refers to (<c>_items</c>, <c>this._byId</c>,
    /// <c>other.Items</c>), and whether it belongs to this object (or is static). Null for anything else.
    /// </summary>
    public static ISymbol? GetOwnedCollection(IOperation? operation, out bool here)
    {
        here = false;
        var (member, instance) = OperationHelpers.Unwrap(operation) switch
        {
            IFieldReferenceOperation field => ((ISymbol)field.Field, field.Instance),
            IPropertyReferenceOperation { Property.IsIndexer: false } property => (property.Property, property.Instance),
            _ => (null, null),
        };

        if (member is null || !OwnershipModel.IsOwnedCollection(member))
        {
            return null;
        }

        here = IsThisOrStatic(instance);
        return member.OriginalDefinition;
    }

    /// <summary><c>_queue.Dequeue()</c>, <c>_stack.Pop()</c> on an <c>[Owns]</c> collection: the caller now owns the element.</summary>
    public static bool ReturnsOwnedElement(IInvocationOperation call)
        => call.TargetMethod.Name is "Dequeue" or "Pop" && GetOwnedCollection(call.Instance, out _) is not null;

    /// <summary>
    /// <c>_byId.TryRemove(id, out var x)</c>, <c>Remove(key, out x)</c>, <c>TryDequeue</c>, <c>TryPop</c>, <c>TryTake</c>
    /// on an <c>[Owns]</c> collection: the out value is the caller's to release when the call returned true.
    /// </summary>
    public static bool IsOwnedOutRemoval(IInvocationOperation call)
    {
        if (call.TargetMethod.Name is not ("TryRemove" or "Remove" or "TryDequeue" or "TryPop" or "TryTake")
            || GetOwnedCollection(call.Instance, out _) is null)
        {
            return false;
        }

        foreach (var argument in call.Arguments)
        {
            if (argument.Parameter?.RefKind == RefKind.Out)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// An <c>out</c> argument whose value the caller owns afterwards: one taken out of an <c>[Owns]</c> collection
    /// (<see cref="IsOwnedOutRemoval"/>), or passed to an <c>[Owned] out</c> parameter (manifest <c>argN=owned</c>).
    /// </summary>
    public static bool IsOwnedOut(IArgumentOperation argument, OwnershipModel model, DisposableTracking tracking)
        => argument.Parameter is { RefKind: RefKind.Out } parameter
           && argument.Parent is IInvocationOperation call
           && (IsOwnedOutRemoval(call)
               || model.GetMethodOwnership(call.TargetMethod, tracking).GetParameter(parameter.Ordinal).Kind == ParameterOwnershipKind.OwnedOut);

    /// <summary>Whether any of the call's <c>out</c> arguments hands the caller an owned value (<see cref="IsOwnedOut"/>).</summary>
    public static bool HasOwnedOut(IInvocationOperation call, OwnershipModel model, DisposableTracking tracking)
    {
        foreach (var argument in call.Arguments)
        {
            if (IsOwnedOut(argument, model, tracking))
            {
                return true;
            }
        }

        return false;
    }

    private static StoreKind ClassifyElement(IOperation? collection, string what, out string description, out ISymbol? owner)
    {
        description = string.Empty;
        owner = GetOwnedCollection(collection, out var here);
        if (owner is not null)
        {
            return here ? StoreKind.OwnedHere : StoreKind.OwnsMember;
        }

        description = what;
        return StoreKind.Unowned;
    }

    private static bool IsThisOrStatic(IOperation? instance)
        => OperationHelpers.Unwrap(instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };

    public static StoreKind ClassifyField(IFieldSymbol field, OwnershipModel model, out string description)
    {
        description = string.Empty;
        if (OwnershipModel.IsOwnsMember(field))
        {
            return StoreKind.OwnsMember;
        }

        if ((field.IsStatic && field.IsReadOnly) || (!field.IsStatic && !model.IsOwnershipAware(field.ContainingType)))
        {
            return StoreKind.Ignored;
        }

        description = (field.IsStatic ? "static field '" : "field '") + field.Name + "'";
        return StoreKind.Unowned;
    }

    public static StoreKind ClassifyProperty(IPropertySymbol property, OwnershipModel model, out string description)
    {
        description = string.Empty;
        if (property.IsIndexer)
        {
            description = "a collection";
            return StoreKind.Unowned;
        }

        if (OwnershipModel.IsOwnsMember(property))
        {
            return StoreKind.OwnsMember;
        }

        if ((property.IsStatic && property.SetMethod is null) || (!property.IsStatic && !model.IsOwnershipAware(property.ContainingType)))
        {
            return StoreKind.Ignored;
        }

        description = (property.IsStatic ? "static property '" : "property '") + property.Name + "'";
        return StoreKind.Unowned;
    }
}
