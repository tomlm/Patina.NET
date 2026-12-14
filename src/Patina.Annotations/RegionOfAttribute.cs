using System;

namespace Patina;

/// <summary>
/// On a return value: the result lives in the region of the receiver (<c>[return: RegionOf]</c>, an arena's
/// <c>NewObject&lt;T&gt;()</c>) or of the named argument (<c>[return: RegionOf(nameof(arena))]</c>). When that is an
/// allocator, the result is allocated from it and lives until the allocator is reset or released; when it is an
/// <see cref="ArenaObjectAttribute"/> value, the result lives as long as that value's region.
/// </summary>
/// <remarks>
/// Only results of an <see cref="ArenaObjectAttribute"/> type (or a pointer to one) get a region. Without the attribute,
/// a method's <see cref="ArenaObjectAttribute"/> result is assumed to come from its arena-object arguments and receiver:
/// it lives as long as the shortest-lived of them (PAT032).
/// </remarks>
[AttributeUsage(AttributeTargets.ReturnValue, Inherited = true, AllowMultiple = true)]
public sealed class RegionOfAttribute : Attribute
{
    /// <summary>The result lives in the receiver's region.</summary>
    public RegionOfAttribute()
    {
    }

    /// <summary>The result lives in the region of the parameter named <paramref name="parameter"/>.</summary>
    public RegionOfAttribute(string parameter) => Parameter = parameter;

    /// <summary>The parameter whose region the result lives in, or null for the receiver.</summary>
    public string? Parameter { get; }
}
