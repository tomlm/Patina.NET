using System;

namespace Patina;

/// <summary>
/// On a parameter: the callee takes ownership, and the caller's variable is given away.
/// On a field or auto-property: the containing type owns the value and must release it in <c>Dispose</c>.
/// </summary>
[AttributeUsage(
    AttributeTargets.Parameter | AttributeTargets.Field | AttributeTargets.Property,
    Inherited = true,
    AllowMultiple = false)]
public sealed class OwnsAttribute : Attribute
{
    /// <summary>
    /// For a pooled array field in a type with generated <c>Dispose</c>: the field or property holding the
    /// <c>ArrayPool&lt;T&gt;</c> it was rented from (use <c>nameof</c>). Defaults to <c>ArrayPool&lt;T&gt;.Shared</c>.
    /// </summary>
    public string? Pool { get; set; }

    /// <summary>
    /// For a type with generated <c>Dispose</c>: the method that releases this field (use <c>nameof</c>), either a
    /// parameterless method on the field's type (<c>Close</c>) or a method of the owning type that takes the field.
    /// </summary>
    public string? Release { get; set; }
}
