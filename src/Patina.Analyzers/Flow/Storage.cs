using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Flow;

/// <summary>Where an assigned value is stored, from Patina's ownership point of view.</summary>
internal enum StoreKind : byte
{
    /// <summary>A local or parameter: flow analysis follows it.</summary>
    Variable,

    /// <summary>An <c>[Owns]</c> field or property: ownership moves to the containing object.</summary>
    OwnsMember,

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
    {
        description = string.Empty;
        switch (OperationHelpers.Unwrap(target))
        {
            case ILocalReferenceOperation or IParameterReferenceOperation:
                return StoreKind.Variable;

            case IFieldReferenceOperation field:
                return ClassifyField(field.Field, model, out description);

            case IPropertyReferenceOperation property:
                return ClassifyProperty(property.Property, model, out description);

            case IArrayElementReferenceOperation:
                description = "an array element";
                return StoreKind.Unowned;

            default:
                return StoreKind.Ignored;
        }
    }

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
