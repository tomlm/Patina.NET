using System;

namespace Patina;

/// <summary>
/// On a parameter: the method may keep the argument in its receiver (<c>[StoredIn]</c>; for a constructor, the new
/// object), or in an object from the region of the named argument (<c>[StoredIn(nameof(arena))]</c>). An
/// <see cref="ArenaObjectAttribute"/> argument must then live at least as long as that receiver or region: an object
/// from an inner region may point to one from an outer region, never the reverse (PAT032).
/// </summary>
/// <remarks>
/// A parameter with neither this nor <see cref="BorrowedAttribute"/> may keep its argument anywhere, so passing an
/// <see cref="ArenaObjectAttribute"/> value to it is PAT032.
/// </remarks>
[AttributeUsage(AttributeTargets.Parameter, Inherited = true, AllowMultiple = false)]
public sealed class StoredInAttribute : Attribute
{
    /// <summary>The argument may be kept in the receiver (for a constructor, the new object).</summary>
    public StoredInAttribute()
    {
    }

    /// <summary>The argument may be kept in an object from the region of the parameter named <paramref name="parameter"/>.</summary>
    public StoredInAttribute(string parameter) => Parameter = parameter;

    /// <summary>The parameter whose region may keep the argument, or null for the receiver.</summary>
    public string? Parameter { get; }
}
