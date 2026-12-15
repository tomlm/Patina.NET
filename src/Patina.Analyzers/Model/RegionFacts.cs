using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace Patina.Analyzers.Model;

/// <summary>
/// Per-compilation facts for arena regions (PAT032-PAT034): which types are <c>[ArenaObject]</c>, which parameters only
/// borrow (<c>[Borrowed]</c>, or a manifest <c>borrowed=</c>/<c>argN=borrows</c> entry), which may be kept
/// (<c>[StoredIn]</c>), and whose region a method's result lives in (<c>[return: RegionOf]</c>).
/// </summary>
internal sealed class RegionFacts
{
    private readonly OwnershipModel _model;
    private readonly ConcurrentDictionary<ITypeSymbol, bool> _arenaTypes = new(SymbolEqualityComparer.Default);

    public RegionFacts(OwnershipModel model)
    {
        _model = model;
        Enabled = model.Compilation.GetTypeByMetadataName("Patina.ArenaObjectAttribute") is not null;
    }

    /// <summary>
    /// Whether the compilation can see <c>[ArenaObject]</c> at all (Patina.Annotations 1.4 or a copy in source). Without
    /// it there are no arena objects, and nothing is analyzed.
    /// </summary>
    public bool Enabled { get; }

    /// <summary>An <c>[ArenaObject]</c> class or struct, or a pointer to one: a value that lives in an arena's region.</summary>
    public bool IsArenaObject(ITypeSymbol? type)
    {
        if (type is IPointerTypeSymbol pointer)
        {
            type = pointer.PointedAtType;
        }

        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        named = named.OriginalDefinition;
        if (_arenaTypes.TryGetValue(named, out var result))
        {
            return result;
        }

        result = OwnershipModel.HasPatinaAttribute(named.GetAttributes(), PatinaNames.ArenaObject);
        _arenaTypes.TryAdd(named, result);
        return result;
    }

    /// <summary>
    /// Whether <paramref name="parameter"/> only borrows its argument: <c>[Borrowed]</c> (on it or the parameter it
    /// overrides), or a manifest <c>borrowed=name</c> or <c>argN=borrows</c> entry. <c>scoped</c> and <c>in</c>/<c>ref</c>
    /// readonly parameters of a ref struct type can't be kept either.
    /// </summary>
    public bool IsBorrowed(IParameterSymbol parameter)
    {
        if (parameter.ScopedKind != ScopedKind.None)
        {
            return true;
        }

        if (parameter.ContainingSymbol is not IMethodSymbol method)
        {
            return false;
        }

        method = (method.ReducedFrom ?? method).OriginalDefinition;
        var ordinal = parameter.Ordinal;
        foreach (var candidate in OwnershipModel.SelfAndOverridden(method))
        {
            if (ordinal < candidate.Parameters.Length
                && OwnershipModel.HasPatinaAttribute(candidate.Parameters[ordinal].GetAttributes(), PatinaNames.Borrowed))
            {
                return true;
            }
        }

        foreach (var entry in _model.GetManifestEntries(method))
        {
            if (entry.BorrowedNames.Contains(parameter.Name) || entry.BorrowedOrdinals.Contains(ordinal))
            {
                return true;
            }
        }

        return Inferred(method, ordinal) is { Region: InferredRegion.Borrowed };
    }

    /// <summary>The inferred facts of a parameter of a method only this compilation calls (null otherwise).</summary>
    private InferredParameter? Inferred(IMethodSymbol method, int ordinal)
        => _model.GetInference(DisposableTracking.Source).Get(method) is { } inferred && ordinal < inferred.Parameters.Length
            ? inferred.Parameters[ordinal]
            : null;

    /// <summary>
    /// <c>[StoredIn]</c> on <paramref name="parameter"/>: the argument may be kept in the receiver (<paramref name="target"/>
    /// null) or in an object from the region of the parameter named <paramref name="target"/>.
    /// </summary>
    public bool TryGetStoredIn(IParameterSymbol parameter, out string? target)
    {
        target = null;
        foreach (var attribute in parameter.OriginalDefinition.GetAttributes())
        {
            if (OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.StoredIn))
            {
                target = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
                return true;
            }
        }

        if (parameter.ContainingSymbol is IMethodSymbol method
            && Inferred((method.ReducedFrom ?? method).OriginalDefinition, parameter.Ordinal) is { Region: InferredRegion.StoredIn } inferred)
        {
            target = inferred.StoredInTarget;
            return true;
        }

        return false;
    }

    /// <summary>
    /// The <c>[return: RegionOf]</c> facts of <paramref name="method"/> (on it or a method it overrides): each entry is a
    /// parameter name, or null for the receiver. Empty when it has none.
    /// </summary>
    public IReadOnlyList<string?> GetRegionOf(IMethodSymbol method)
    {
        List<string?>? result = null;
        method = (method.ReducedFrom ?? method).OriginalDefinition;
        foreach (var candidate in OwnershipModel.SelfAndOverridden(method))
        {
            foreach (var attribute in candidate.GetReturnTypeAttributes())
            {
                if (OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.RegionOf))
                {
                    (result ??= new List<string?>()).Add(attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null);
                }
            }

            if (result is not null)
            {
                return result;
            }
        }

        foreach (var implemented in method.ExplicitInterfaceImplementations)
        {
            return GetRegionOf(implemented);
        }

        if (_model.GetInference(DisposableTracking.Source).Get(method) is { HasRegionOf: true } inferred)
        {
            return new[] { inferred.RegionOf };
        }

        return System.Array.Empty<string?>();
    }
}
