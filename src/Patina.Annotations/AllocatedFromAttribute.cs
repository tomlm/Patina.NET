using System;

namespace Patina;

/// <summary>
/// On a method's return value (<c>[return: AllocatedFrom]</c>): the caller owns the returned value, and it was allocated
/// from an allocator: the instance the method is called on (a pool's <c>New()</c>), or, with a parameter name
/// (<c>[return: AllocatedFrom(nameof(pool))]</c>), the argument passed for that parameter. The value must be released
/// before the allocator is, and must not escape anywhere that could outlive it (PAT025). Implies <c>[return: Owned]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.ReturnValue, Inherited = true, AllowMultiple = false)]
public sealed class AllocatedFromAttribute : Attribute
{
    /// <summary>The value comes from the instance the method is called on.</summary>
    public AllocatedFromAttribute()
    {
    }

    /// <summary>The value comes from the argument passed for <paramref name="parameter"/>.</summary>
    /// <param name="parameter">The allocator parameter's name: <c>nameof(pool)</c>.</param>
    public AllocatedFromAttribute(string parameter) => Parameter = parameter;

    /// <summary>The allocator parameter's name, or null when the allocator is the instance.</summary>
    public string? Parameter { get; }
}
