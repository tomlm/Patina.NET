using System;

namespace Patina;

/// <summary>
/// Ownership of the method's <see cref="OwnsAttribute"/> parameters moves only when the method returns
/// <see cref="ReturnValue"/>. Use it for try-patterns such as <c>bool TryAdd([Owns] Stream s)</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class OwnershipTransferredIfAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="returnValue">The return value that indicates ownership was transferred.</param>
    public OwnershipTransferredIfAttribute(bool returnValue)
    {
        ReturnValue = returnValue;
    }

    /// <summary>The return value that indicates ownership was transferred.</summary>
    public bool ReturnValue { get; }
}
