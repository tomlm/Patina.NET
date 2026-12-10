using System;

namespace Patina;

/// <summary>
/// On a parameter: the callee takes ownership, and the caller's variable is moved.
/// On a field or auto-property: the containing type owns the value and must release it in <c>Dispose</c>.
/// </summary>
[AttributeUsage(
    AttributeTargets.Parameter | AttributeTargets.Field | AttributeTargets.Property,
    Inherited = true,
    AllowMultiple = false)]
public sealed class OwnsAttribute : Attribute
{
}
