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

    /// <summary>A field, property, indexer, or array element that does not own the value (PAT005).</summary>
    Unowned,

    /// <summary>Somewhere Patina does not judge, such as a static readonly field (a process-lifetime singleton).</summary>
    Ignored,
}

internal static class Storage
{
    public static StoreKind Classify(IOperation? target, out string description)
    {
        description = string.Empty;
        switch (OperationHelpers.Unwrap(target))
        {
            case ILocalReferenceOperation or IParameterReferenceOperation:
                return StoreKind.Variable;

            case IFieldReferenceOperation field:
                return ClassifyField(field.Field, out description);

            case IPropertyReferenceOperation property:
                return ClassifyProperty(property.Property, out description);

            case IArrayElementReferenceOperation:
                description = "an array element";
                return StoreKind.Unowned;

            default:
                return StoreKind.Ignored;
        }
    }

    public static StoreKind ClassifyField(IFieldSymbol field, out string description)
    {
        description = string.Empty;
        if (OwnershipModel.IsOwnsMember(field))
        {
            return StoreKind.OwnsMember;
        }

        if (field.IsStatic && field.IsReadOnly)
        {
            return StoreKind.Ignored;
        }

        description = (field.IsStatic ? "static field '" : "field '") + field.Name + "'";
        return StoreKind.Unowned;
    }

    public static StoreKind ClassifyProperty(IPropertySymbol property, out string description)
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

        if (property.IsStatic && property.SetMethod is null)
        {
            return StoreKind.Ignored;
        }

        description = (property.IsStatic ? "static property '" : "property '") + property.Name + "'";
        return StoreKind.Unowned;
    }
}
