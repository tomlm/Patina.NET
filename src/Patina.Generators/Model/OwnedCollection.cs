using System.Linq;
using Microsoft.CodeAnalysis;

namespace Patina.Generation;

/// <summary>
/// An <c>[Owns]</c> member whose type is a collection of disposables (<c>List&lt;Stream&gt;</c>,
/// <c>Dictionary&lt;string, Connection&gt;</c>, <c>Stream[]</c>): the containing object owns every element, and
/// releasing the member means releasing each of them. A collection that is itself disposable is released as a
/// whole instead, and an array named with <c>[Owns(Pool = ...)]</c> is a pooled buffer.
/// </summary>
internal static class OwnedCollection
{
    /// <summary>
    /// The element type of a collection of disposables, and the member suffix that enumerates the elements
    /// (<c>".Values"</c> for a dictionary, empty otherwise). False for anything else.
    /// </summary>
    public static bool TryGetElements(ITypeSymbol type, out ITypeSymbol element, out string source)
    {
        element = null!;
        source = string.Empty;
        if (IsReleasable(type))
        {
            return false;
        }

        if (type is IArrayTypeSymbol array)
        {
            element = array.ElementType;
            return IsReleasable(element);
        }

        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        ITypeSymbol? enumerated = null;
        foreach (var candidate in new[] { named }.Concat(named.AllInterfaces))
        {
            var definition = candidate.OriginalDefinition;
            if (definition.TypeArguments.Length == 2
                && definition.Name is "IDictionary" or "IReadOnlyDictionary"
                && IsSystemCollectionsGeneric(definition.ContainingNamespace))
            {
                element = candidate.TypeArguments[1];
                source = ".Values";
                return IsReleasable(element);
            }

            if (definition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            {
                enumerated ??= candidate.TypeArguments[0];
            }
        }

        if (enumerated is null)
        {
            return false;
        }

        element = enumerated;
        return IsReleasable(element);
    }

    /// <summary>Whether the type is <c>IDisposable</c> or <c>IAsyncDisposable</c>.</summary>
    public static bool IsReleasable(ITypeSymbol type)
    {
        if (type is ITypeParameterSymbol parameter)
        {
            return parameter.ConstraintTypes.Any(IsReleasable);
        }

        return IsDisposableInterface(type) || type.AllInterfaces.Any(IsDisposableInterface);
    }

    private static bool IsDisposableInterface(ITypeSymbol type)
        => type.SpecialType == SpecialType.System_IDisposable
           || (type is { Name: "IAsyncDisposable", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } });

    private static bool IsSystemCollectionsGeneric(INamespaceSymbol? ns)
        => ns is { Name: "Generic", ContainingNamespace: { Name: "Collections", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } };
}
